using Microsoft.Extensions.Options;

namespace TeamsSupport.Web;

/// <summary>
/// Adds hardening headers, rejects cross-origin browser requests and, outside production,
/// allows CORS from a loopback <c>PUBLIC_URL</c> (a Vite dev server). Preflights end here with 204.
/// </summary>
public sealed class OriginPolicyMiddleware(
    RequestDelegate next, IOptions<BrokerHostOptions> options, IWebHostEnvironment environment)
{
    private readonly string? _publicOrigin = Authority(options.Value.PublicUrl);
    private readonly string? _developmentOrigin =
        environment.IsProduction() ? null : LoopbackAuthority(options.Value.PublicUrl);

    /// <summary>Applies the origin policy to one request.</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        AddHardeningHeaders(context.Response);
        var origin = context.Request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin) && !IsAllowed(origin, context.Request))
        {
            await ApiErrors.WriteAsync(
                context, StatusCodes.Status403Forbidden, "origin_not_allowed", "This origin is not allowed.");
            return;
        }
        if (!string.IsNullOrEmpty(origin) && origin == _developmentOrigin)
        {
            AddDevelopmentCorsHeaders(context.Response, origin);
        }
        if (HttpMethods.IsOptions(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        await next(context);
    }

    /// <summary>True for the public origin (or this host when none is configured) and the dev origin.</summary>
    private bool IsAllowed(string origin, HttpRequest request) =>
        origin == (_publicOrigin ?? $"{request.Scheme}://{request.Host}") || origin == _developmentOrigin;

    /// <summary>
    /// Disables sniffing and caching, and limits referrers to same-origin requests: Easy Auth rejects
    /// cookie-authenticated POSTs without a same-site Referer as cross-site request forgery.
    /// </summary>
    private static void AddHardeningHeaders(HttpResponse response)
    {
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "same-origin";
        response.Headers.CacheControl = "no-store";
    }

    /// <summary>Allows the loopback dev origin to call the API with the companion's headers.</summary>
    private static void AddDevelopmentCorsHeaders(HttpResponse response, string origin)
    {
        response.Headers.AccessControlAllowOrigin = origin;
        response.Headers.AccessControlAllowMethods = "GET,POST,OPTIONS";
        response.Headers.AccessControlAllowHeaders =
            "Authorization,Content-Type,X-Capture-Generation,X-Requested-With";
        response.Headers.Vary = "Origin";
    }

    /// <summary>The scheme and authority of an absolute URL, or null.</summary>
    private static string? Authority(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : null;

    /// <summary>The authority of a loopback URL, or null for any other host.</summary>
    private static string? LoopbackAuthority(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host is "localhost" or "127.0.0.1" or "[::1]"
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;
}
