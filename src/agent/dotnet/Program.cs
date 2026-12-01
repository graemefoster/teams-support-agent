using Microsoft.Agents.Hosting.AspNetCore;
using TeamsSupport.Agent;
using IMiddleware = Microsoft.Agents.Builder.IMiddleware;

var builder = WebApplication.CreateBuilder(args);
builder.AddSupportTelemetry();
var settings = AgentSettings.Load(builder.Configuration);
builder.AddPlayground(settings);
var foundryHosted = AgentHostingExtensions.IsFoundryHosted(settings, builder.Configuration);

builder.Services.AddSingleton(settings);
builder.Services.AddSupportCredential(settings, builder.Configuration);
builder.Services.AddHttpClient<BrokerClient>();
builder.Services.AddSingleton<ScreenConversationStore>();
builder.Services.AddHttpClient<IScreenSpecialistClient, ScreenSpecialistClient>();
builder.Services.AddSupportChatClient(settings);
builder.Services.AddSingleton<ISupportOrchestrator, MagenticSupportOrchestrator>();
builder.Services.AddSingleton<IMiddleware[]>(services =>
[
    ActivatorUtilities.CreateInstance<TeamsMessageValidationMiddleware>(services),
]);
builder.Services.AddActivityHttpLogging();
builder.Services.AddAgentAspNetAuthentication(
    settings.BotClientId, settings.TenantId);
builder.AddAgentDefaults()
    .AddAgent<ScreenSupportAgent>()
    .AddAgentAuthorization(_ => { }, forceEnable: true);

var app = builder.Build();
app.UseActivityHttpLogging();
app.MapHealthProbes();
app.MapPlayground();
app.UseAgents();
app.MapDefaultAgentEndpoints();
app.MapActivityMessages(settings, foundryHosted);
await app.RunAsync();

public partial class Program;
