using Microsoft.AspNetCore.Diagnostics;

namespace TeamsSupport.Web;

/// <summary>Writes the broker's JSON error body: <c>{ code, message }</c>.</summary>
public static class ApiErrors
{
    /// <summary>Writes an error response unless the response has already started.</summary>
    public static async Task WriteAsync(HttpContext context, int statusCode, string code, string message)
    {
        if (context.Response.HasStarted)
        {
            return;
        }
        context.Response.Clear();
        context.Response.StatusCode = statusCode;
        await context.Response.WriteAsJsonAsync(new ApiError(code, message));
    }

    /// <summary>Returns a JSON 404 for unknown broker routes.</summary>
    public static IResult RouteNotFound() =>
        Results.Json(new ApiError("not_found", "Route not found."), statusCode: StatusCodes.Status404NotFound);
}

/// <summary>The JSON error body returned by broker routes.</summary>
public sealed record ApiError(string Code, string Message);

/// <summary>
/// Converts exceptions into JSON errors: <see cref="ApiException"/> keeps its status and code,
/// malformed or oversized bodies become 400/413, and anything else is logged and returned as 500.
/// </summary>
public sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    /// <inheritdoc />
    public async ValueTask<bool> TryHandleAsync(
        HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        if (context.RequestAborted.IsCancellationRequested)
        {
            return true;
        }
        await (exception switch
        {
            ApiException rejection => WriteRejectionAsync(context, rejection),
            BadHttpRequestException bad => WriteBadRequestAsync(context, bad),
            _ => WriteFailureAsync(context, exception),
        });
        return true;
    }

    /// <summary>Logs an expected rejection and writes its status and code.</summary>
    private Task WriteRejectionAsync(HttpContext context, ApiException rejection)
    {
        logger.Log(
            rejection.StatusCode == 401 ? LogLevel.Information : LogLevel.Warning,
            "request_rejected method={Method} path={Path} status={Status} code={Code} message={Message}",
            context.Request.Method, context.Request.Path, rejection.StatusCode, rejection.Code, rejection.Message);
        return ApiErrors.WriteAsync(context, rejection.StatusCode, rejection.Code, rejection.Message);
    }

    /// <summary>Writes a 413 for oversized bodies and a 400 for other malformed requests.</summary>
    private static Task WriteBadRequestAsync(HttpContext context, BadHttpRequestException bad) =>
        bad.StatusCode == StatusCodes.Status413PayloadTooLarge
            ? ApiErrors.WriteAsync(context, bad.StatusCode, "payload_too_large", "Request exceeds the size limit.")
            : ApiErrors.WriteAsync(context, bad.StatusCode, "invalid_request", "Invalid request body.");

    /// <summary>Logs an unexpected failure and writes a generic 500.</summary>
    private Task WriteFailureAsync(HttpContext context, Exception exception)
    {
        logger.LogError(exception, "request_failed method={Method} path={Path} trace_id={TraceId}",
            context.Request.Method, context.Request.Path, context.TraceIdentifier);
        return ApiErrors.WriteAsync(context, StatusCodes.Status500InternalServerError,
            "server_error", "The request could not be completed. Please try again.");
    }
}
