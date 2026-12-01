using Azure.AI.AgentServer.Core;
using Microsoft.Agents.AI.Foundry.Hosting;
using OpenTelemetry.Trace;
using TeamsSupport.ScreenSpecialist;

var hostBuilder = AgentHost.CreateBuilder(args);
hostBuilder.ConfigureTracing(tracing =>
    tracing
        .AddSource("Experimental.Microsoft.Extensions.AI", "Microsoft.Agents.AI", "Experimental.ModelContextProtocol")
        .AddHttpClientInstrumentation());
var builder = hostBuilder.WebApplicationBuilder;
var settings = ScreenSpecialistSettings.Load(builder.Configuration);

builder.Services.AddScreenSpecialist(settings);
builder.AddFoundryResponses();

var hostApp = hostBuilder.Build();
var app = hostApp.App;
app.UseMiddleware<CaptureRequestContextMiddleware>();
app.MapGet("/healthz", () => Results.Json(new
{
    status = "ok",
    protocol = "responses",
}));
app.MapGet("/liveness", () => Results.Ok());
app.MapFoundryResponses();

await hostApp.RunAsync();

public partial class Program;
