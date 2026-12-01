using System.ClientModel.Primitives;
using System.Security.Claims;
using Azure.Core;
using Azure.Identity;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Hosting.AspNetCore;
using Microsoft.AspNetCore.HttpLogging;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;

namespace TeamsSupport.Agent;

/// <summary>Service registration and endpoint wiring used by <c>Program.cs</c>.</summary>
public static class AgentHostingExtensions
{
    private static readonly string[] LoggedRequestHeaders =
    [
        "Host", "Content-Type", "Content-Length", "User-Agent", "Accept",
        "X-Forwarded-Proto", "X-Forwarded-Host", "traceparent",
        "x-ms-request-id", "x-request-id", "x-correlation-id",
    ];

    /// <summary>Returns whether the agent runs as a Foundry hosted agent (non-local with a Foundry session ID).</summary>
    public static bool IsFoundryHosted(AgentSettings settings, IConfiguration configuration) =>
        !settings.Local &&
        !string.IsNullOrWhiteSpace(configuration["FOUNDRY_AGENT_SESSION_ID"]);

    /// <summary>
    /// Registers the Azure credential: workload identity or Azure CLI for local runs,
    /// otherwise <see cref="DefaultAzureCredential"/>, all scoped to the configured tenant.
    /// </summary>
    public static IServiceCollection AddSupportCredential(
        this IServiceCollection services, AgentSettings settings, IConfiguration configuration) =>
        services.AddSingleton<TokenCredential>(_ =>
            settings.Local
                ? CreateLocalCredential(settings, configuration)
                : new DefaultAzureCredential(new DefaultAzureCredentialOptions
                {
                    TenantId = settings.TenantId,
                }));

    private static TokenCredential CreateLocalCredential(
        AgentSettings settings, IConfiguration configuration) =>
        configuration["Connections:ServiceConnection:Settings:AuthType"] == "WorkloadIdentity"
            ? new WorkloadIdentityCredential(new WorkloadIdentityCredentialOptions
            {
                TenantId = settings.TenantId,
                ClientId = settings.BotClientId,
                TokenFilePath = configuration["Connections:ServiceConnection:Settings:FederatedTokenFile"],
            })
            : new AzureCliCredential(new AzureCliCredentialOptions
            {
                TenantId = settings.TenantId,
            });

    /// <summary>Registers the model chat client: Azure OpenAI Responses with Entra auth and stored output disabled.</summary>
    public static IServiceCollection AddSupportChatClient(
        this IServiceCollection services, AgentSettings settings) =>
        services.AddSingleton<IChatClient>(provider =>
        {
            var credential = provider.GetRequiredService<TokenCredential>();
            var openAi = new OpenAIClient(
                new BearerTokenPolicy(credential, "https://cognitiveservices.azure.com/.default"),
                new OpenAIClientOptions { Endpoint = settings.ModelEndpoint });
            return openAi.GetResponsesClient()
                .AsIChatClientWithStoredOutputDisabled(settings.ModelDeployment);
        });

    /// <summary>Configures HTTP logging of method, path, status and an allow-list of non-sensitive request headers.</summary>
    public static IServiceCollection AddActivityHttpLogging(this IServiceCollection services) =>
        services.AddHttpLogging(options =>
        {
            options.LoggingFields = HttpLoggingFields.RequestMethod |
                HttpLoggingFields.RequestPath | HttpLoggingFields.RequestHeaders |
                HttpLoggingFields.ResponseStatusCode;
            options.CombineLogs = true;
            options.RequestHeaders.Clear();
            foreach (var header in LoggedRequestHeaders)
            {
                options.RequestHeaders.Add(header);
            }
        });

    /// <summary>Enables HTTP logging only for the Activity Protocol message routes.</summary>
    public static WebApplication UseActivityHttpLogging(this WebApplication app)
    {
        app.UseWhen(
            context => context.Request.Path == "/activity/messages" ||
                context.Request.Path == "/api/messages",
            branch => branch.UseHttpLogging());
        return app;
    }

    /// <summary>Maps <c>/healthz</c> plus the hosted-agent <c>/readiness</c> and <c>/liveness</c> probes.</summary>
    public static WebApplication MapHealthProbes(this WebApplication app)
    {
        app.MapGet("/healthz", () => Results.Json(new
        {
            status = "ok",
            protocol = "activity",
        }));
        app.MapGet("/readiness", () => Results.Ok());
        app.MapGet("/liveness", () => Results.Ok());
        return app;
    }

    /// <summary>
    /// Maps <c>/activity/messages</c>: behind Foundry's gateway, or otherwise with the
    /// SDK's JWT-authenticated agent endpoint.
    /// </summary>
    public static WebApplication MapActivityMessages(
        this WebApplication app, AgentSettings settings, bool foundryHosted)
    {
        if (foundryHosted)
        {
            app.MapFoundryActivityMessages(settings);
        }
        else
        {
            app.MapAgentApplicationEndpoints(
                requireAuth: true, defaultPath: "/activity/messages");
        }
        return app;
    }

    /// <summary>
    /// Foundry authenticates ingress at its isolated gateway, so this route is anonymous.
    /// The claims set here only select the SDK's outbound bot identity; they are not
    /// assertions about the sender, and tenant/user/conversation validation still runs.
    /// </summary>
    private static void MapFoundryActivityMessages(this WebApplication app, AgentSettings settings) =>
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
