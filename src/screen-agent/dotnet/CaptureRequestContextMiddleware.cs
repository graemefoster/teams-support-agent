using System.Security.Cryptography;
using System.Text;

namespace TeamsSupport.ScreenSpecialist;

/// <summary>
/// Guards the Foundry <c>/responses</c> route: enforces the local bearer token in local mode and
/// establishes the request's <see cref="CaptureRequestContext"/> for the agent run.
/// </summary>
public sealed class CaptureRequestContextMiddleware(
    RequestDelegate next,
    ScreenSpecialistSettings settings)
{
    /// <summary>
    /// Passes non-<c>/responses</c> requests straight through. For <c>/responses</c>, returns 401
    /// for a missing or wrong local bearer token, 400 for malformed capture context, and otherwise
    /// runs the rest of the pipeline with the capture authorization in scope.
    /// </summary>
    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/responses", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        if (settings.Local && !IsAuthorizedLocalBearer(context.Request.Headers.Authorization.ToString(), settings.LocalServiceToken!))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        CaptureAuthorization? authorization;
        try
        {
            authorization = await ReadCaptureAuthorizationAsync(context);
        }
        catch (InvalidDataException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using (CaptureRequestContext.Push(authorization))
        {
            await next(context);
        }
    }

    /// <summary>
    /// Reads capture authorization from the headers, falling back to the request metadata.
    /// </summary>
    private static async Task<CaptureAuthorization?> ReadCaptureAuthorizationAsync(HttpContext context) =>
        CaptureRequestContext.TryReadFromHeaders(context.Request.Headers) ??
        await CaptureRequestContext.TryReadFromMetadataAsync(context.Request, context.RequestAborted);

    /// <summary>
    /// Compares the <c>Authorization: Bearer</c> value with the expected token in constant time.
    /// </summary>
    private static bool IsAuthorizedLocalBearer(string header, string expectedToken)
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
}
