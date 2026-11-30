using Azure.Core;
using Azure.Identity;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Hosting.AspNetCore;
using Microsoft.AspNetCore.HttpLogging;
using System.Security.Claims;
using TeamsSupport.Agent;

var builder = WebApplication.CreateBuilder(args);
var settings = AgentSettings.Load(builder.Configuration);
var foundryHosted = !settings.Local &&
    !string.IsNullOrWhiteSpace(
        builder.Configuration["FOUNDRY_AGENT_SESSION_ID"]);
if (settings.Playground is { } playground)
{
    if (!builder.Environment.IsDevelopment() ||
        !string.IsNullOrWhiteSpace(
            builder.Configuration["FOUNDRY_AGENT_SESSION_ID"]))
    {
        throw new InvalidOperationException(
            "Playground is only supported in local Development hosts.");
    }
    builder.WebHost.ConfigureKestrel(options =>
        options.Listen(System.Net.IPAddress.Loopback, playground.Port));
}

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
builder.Services.AddHttpClient<BrokerClient>();
builder.Services.AddHttpClient<SupportModel>();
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
