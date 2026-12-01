using Azure.Identity;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.Agents.Core.Telemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace TeamsSupport.Agent;

public static class Telemetry
{
    private static readonly string[] ProbePaths = ["/healthz", "/readiness", "/liveness"];

    /// <summary>
    /// Sends requests, dependencies and logs to Application Insights when
    /// APPLICATIONINSIGHTS_CONNECTION_STRING is set. Ingestion uses Entra (the app's
    /// managed identity via AZURE_CLIENT_ID); the component has local auth disabled.
    /// </summary>
    public static WebApplicationBuilder AddSupportTelemetry(this WebApplicationBuilder builder)
    {
        if (string.IsNullOrWhiteSpace(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
        {
            return builder;
        }

        builder.Services.AddOpenTelemetry()
            .UseAzureMonitor(options => options.Credential = new DefaultAzureCredential())
            .WithTracing(tracing => tracing.AddSource(
                AgentsTelemetry.SourceName, "Microsoft.Agents.AI*", "Experimental.Microsoft.Extensions.AI*"))
            .WithMetrics(metrics => metrics.AddMeter(AgentsTelemetry.SourceName));
        builder.Services.Configure<OpenTelemetry.Instrumentation.AspNetCore.AspNetCoreTraceInstrumentationOptions>(
            options => options.Filter = context =>
                !ProbePaths.Any(path => context.Request.Path.StartsWithSegments(path)));
        return builder;
    }
}
