using Azure.Identity;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace TeamsSupport.Web;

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
            .WithTracing(tracing => tracing.AddSource("ModelContextProtocol*"));
        builder.Services.Configure<OpenTelemetry.Instrumentation.AspNetCore.AspNetCoreTraceInstrumentationOptions>(
            options => options.Filter = context =>
                !ProbePaths.Any(path => context.Request.Path.StartsWithSegments(path)) &&
                !IsSessionPoll(context.Request));
        return builder;
    }

    /// <summary>
    /// True for the companion's polling routes (<c>GET /api/session</c> and the
    /// <c>GET /api/capture-request</c> long poll). Recording them and their Table reads would use
    /// most of the daily ingestion cap; failures are still logged.
    /// </summary>
    public static bool IsSessionPoll(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) &&
        (request.Path.Equals("/api/session") || request.Path.Equals("/api/capture-request"));

    /// <summary>Suppresses dependency tracing (for example Table reads) for the current scope.</summary>
    public static IDisposable SuppressTracing() => SuppressInstrumentationScope.Begin();
}
