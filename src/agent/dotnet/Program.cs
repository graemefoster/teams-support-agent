using System.ClientModel.Primitives;
using Azure.Core;
using Azure.Identity;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Hosting.AspNetCore;
using Microsoft.AspNetCore.HttpLogging;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;
using System.Security.Claims;
using TeamsSupport.Agent;
using IMiddleware = Microsoft.Agents.Builder.IMiddleware;

var builder = WebApplication.CreateBuilder(args);
var settings = AgentSettings.Load(builder.Configuration);
builder.AddPlayground(settings);
var foundryHosted = !settings.Local &&
    !string.IsNullOrWhiteSpace(
        builder.Configuration["FOUNDRY_AGENT_SESSION_ID"]);

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<TokenCredential>(_ =>
    settings.Local
        ? builder.Configuration["Connections:ServiceConnection:Settings:AuthType"] == "WorkloadIdentity"
            ? new WorkloadIdentityCredential(new WorkloadIdentityCredentialOptions
            {
                TenantId = settings.TenantId,
                ClientId = settings.BotClientId,
                TokenFilePath = builder.Configuration["Connections:ServiceConnection:Settings:FederatedTokenFile"],
            })
            : new AzureCliCredential(new AzureCliCredentialOptions
            {
                TenantId = settings.TenantId,
            })
        : new DefaultAzureCredential(new DefaultAzureCredentialOptions
        {
            TenantId = settings.TenantId,
        }));
builder.Services.AddHttpClient<BrokerClient>();
builder.Services.AddHttpClient<SupportModel>();
builder.Services.AddHttpClient<DelegatedGraphClient>();
builder.Services.AddSingleton<ScreenConversationStore>();
builder.Services.AddHttpClient<IScreenSpecialistClient, ScreenSpecialistClient>();
builder.Services.AddSingleton<IChatClient>(services =>
{
    var credential = services.GetRequiredService<TokenCredential>();
    var openAi = new OpenAIClient(
        new BearerTokenPolicy(credential, "https://cognitiveservices.azure.com/.default"),
        new OpenAIClientOptions { Endpoint = settings.ModelEndpoint });
    return openAi.GetResponsesClient()
        .AsIChatClientWithStoredOutputDisabled(settings.ModelDeployment);
});
builder.Services.AddSingleton<ISupportOrchestrator, MagenticSupportOrchestrator>();
builder.Services.AddSingleton<IMiddleware[]>(services =>
[
    ActivatorUtilities.CreateInstance<TeamsSsoValidationMiddleware>(services),
]);
builder.Services.AddHttpLogging(options =>
{
    options.LoggingFields = HttpLoggingFields.RequestMethod |
        HttpLoggingFields.RequestPath | HttpLoggingFields.RequestHeaders |
        HttpLoggingFields.ResponseStatusCode;
    options.CombineLogs = true;
    options.RequestHeaders.Clear();
    foreach (var header in new[]
    {
        "Host", "Content-Type", "Content-Length", "User-Agent", "Accept",
        "X-Forwarded-Proto", "X-Forwarded-Host", "traceparent",
        "x-ms-request-id", "x-request-id", "x-correlation-id",
    })
    {
        options.RequestHeaders.Add(header);
    }
});
builder.Services.AddAgentAspNetAuthentication(
    settings.BotClientId, settings.TenantId);
builder.AddAgentDefaults()
    .AddAgent<ScreenSupportAgent>()
    .AddAgentAuthorization(_ => { }, forceEnable: true);

var app = builder.Build();
app.UseWhen(
    context => context.Request.Path == "/activity/messages" ||
        context.Request.Path == "/api/messages",
    branch => branch.UseHttpLogging());
app.MapGet("/healthz", () => Results.Json(new
{
    status = "ok",
    protocol = "activity",
}));
app.MapGet("/readiness", () => Results.Ok());
app.MapGet("/liveness", () => Results.Ok());
app.MapPlayground();
app.UseAgents();
app.MapDefaultAgentEndpoints();
if (foundryHosted)
{
    // Foundry authenticates ingress at its isolated gateway. These claims select
    // the SDK's outbound bot identity; they are not assertions about the sender.
    app.MapPost("/activity/messages", async (
        HttpContext context,
        IAgentHttpAdapter adapter,
        IAgent agent,
        CancellationToken cancellationToken) =>
    {
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("appid", settings.BotClientId),
            new Claim("aud", settings.BotClientId),
        ], "Bearer"));
        await adapter.ProcessAsync(
            context.Request, context.Response, agent, cancellationToken);
    }).AllowAnonymous();
}
else
{
    app.MapAgentApplicationEndpoints(
        requireAuth: true, defaultPath: "/activity/messages");
}
await app.RunAsync();

public partial class Program;
