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

    // The companion polls GET /api/session every second; recording it (and its Table
    // reads) would use most of the daily ingestion cap. Failures are still logged.
    public static bool IsSessionPoll(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) && request.Path.Equals("/api/session");

    public static IDisposable SuppressTracing() => SuppressInstrumentationScope.Begin();
}
