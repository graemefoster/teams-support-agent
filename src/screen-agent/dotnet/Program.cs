using System.ClientModel.Primitives;
using System.Security.Cryptography;
using System.Text;
using Azure.AI.AgentServer.Core;
using Azure.Core;
using Azure.Identity;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Foundry.Hosting;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;
using OpenTelemetry.Trace;
using TeamsSupport.ScreenSpecialist;

var hostBuilder = AgentHost.CreateBuilder(args);
hostBuilder.ConfigureTracing(tracing =>
    tracing
        .AddSource("Experimental.Microsoft.Extensions.AI", "Microsoft.Agents.AI", "Experimental.ModelContextProtocol")
        .AddHttpClientInstrumentation());
var builder = hostBuilder.WebApplicationBuilder;
var settings = ScreenSpecialistSettings.Load(builder.Configuration);

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<TokenCredential>(_ =>
    settings.Local
        ? new AzureCliCredential(new AzureCliCredentialOptions
        {
            TenantId = settings.TenantId,
        })
        : new DefaultAzureCredential(new DefaultAzureCredentialOptions
        {
            TenantId = settings.TenantId,
        }));
builder.Services.AddHttpClient("mcp");
builder.Services.AddSingleton<IScreenCaptureClient>(services =>
    new ScreenBrokerClient(
        services.GetRequiredService<IHttpClientFactory>().CreateClient("mcp"),
        services.GetRequiredService<ScreenSpecialistSettings>(),
        services.GetRequiredService<TokenCredential>()));
builder.Services.AddSingleton<IChatClient>(services =>
{
    var credential = services.GetRequiredService<TokenCredential>();
    var openAi = new OpenAIClient(
        new BearerTokenPolicy(credential, "https://cognitiveservices.azure.com/.default"),
        new OpenAIClientOptions { Endpoint = settings.ModelEndpoint });
    return openAi.GetResponsesClient()
        .AsIChatClientWithStoredOutputDisabled(settings.ModelDeployment)
        .AsBuilder()
        .UseOpenTelemetry()
        .Build();
});
builder.Services.AddSingleton<AIAgent>(services =>
{
    var chatClient = services.GetRequiredService<IChatClient>();
    var inner = new ChatClientAgent(
        chatClient,
        new ChatClientAgentOptions
        {
            Name = "ScreenSpecialist",
            Description = "Inspects authorized screenshots from the user's shared browser tab and answers screen-related follow-ups.",
            ChatHistoryProvider = new InMemoryChatHistoryProvider(new InMemoryChatHistoryProviderOptions
            {
                StorageInputRequestMessageFilter = ScreenSpecialistAgent.RemoveCapturedContent,
            }),
            ChatOptions = new ChatOptions
            {
                Instructions = SkillCatalog.BuildInstructions(ScreenSpecialistAgent.Instructions),
                MaxOutputTokens = 1400,
            },
        });
    return new ScreenSpecialistAgent(
        inner,
        services.GetRequiredService<IScreenCaptureClient>(),
        services.GetRequiredService<ILogger<ScreenSpecialistAgent>>(),
        settings.McpEndpoint);
});

if (settings.SessionStoreDirectory is not null)
{
    Directory.CreateDirectory(settings.SessionStoreDirectory);
    builder.Services.AddSingleton<AgentSessionStore>(
        new FileSystemAgentSessionStore(settings.SessionStoreDirectory));
}

builder.AddFoundryResponses();

var hostApp = hostBuilder.Build();
var app = hostApp.App;
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/responses", StringComparison.OrdinalIgnoreCase))
    {
        if (settings.Local && !IsAuthorizedLocalBearer(context.Request.Headers.Authorization.ToString(), settings.LocalServiceToken!))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        CaptureAuthorization? authorization;
        try
        {
            authorization = CaptureRequestContext.TryReadFromHeaders(context.Request.Headers) ??
                await CaptureRequestContext.TryReadFromMetadataAsync(context.Request, context.RequestAborted);
        }
        catch (InvalidDataException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using (CaptureRequestContext.Push(authorization))
        {
            await next();
        }
        return;
    }

    await next();
});
app.MapGet("/healthz", () => Results.Json(new
{
    status = "ok",
    protocol = "responses",
}));
app.MapGet("/liveness", () => Results.Ok());
app.MapFoundryResponses();

await hostApp.RunAsync();

static bool IsAuthorizedLocalBearer(string header, string expectedToken)
{
    const string prefix = "Bearer ";
    if (!header.StartsWith(prefix, StringComparison.Ordinal))
    {
        return false;
    }

    var provided = Encoding.UTF8.GetBytes(header[prefix.Length..]);
    var expected = Encoding.UTF8.GetBytes(expectedToken);
    return provided.Length == expected.Length &&
        CryptographicOperations.FixedTimeEquals(provided, expected);
}

public partial class Program;
