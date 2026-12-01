using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace TeamsSupport.Web;

/// <summary>Companion API settings (configuration section <c>Companion</c>).</summary>
public sealed class CompanionOptions
{
    /// <summary>The configuration section name.</summary>
    public const string Section = "Companion";

    /// <summary>How long <c>GET /api/capture-request</c> waits before answering 204.</summary>
    [Range(typeof(TimeSpan), "00:00:00.001", "00:02:00")]
    public TimeSpan CaptureRequestWait { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// The companion page's API under <c>/api</c>. Every route acts on the session owned by the
/// signed-in Easy Auth user (tenant and object ID) and never returns the transcript.
/// </summary>
public static class CompanionEndpoints
{
    /// <summary>Maps the companion routes behind the companion user policy.</summary>
    public static RouteGroupBuilder MapCompanionApi(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api")
            .RequireAuthorization(BrokerPolicies.CompanionUser)
            .AddEndpointFilter(RequireXmlHttpRequestForPosts);
        api.MapGet("/session", GetSessionAsync);
        api.MapGet("/capture-request", WaitForCaptureRequestAsync);
        api.MapPost("/sharing", SetSharingAsync);
        api.MapPost("/frames/{captureId}", UploadFrameAsync).DisableAntiforgery();
        api.MapPost("/pageframes/{captureId}", UploadPageFrameAsync);
        api.MapPost("/diagnostics", RecordDiagnostic);
        api.MapPost("/end", EndSessionAsync);
        api.MapFallback("{**path}", ApiErrors.RouteNotFound);
        return api;
    }

    /// <summary>Returns the caller's session, or 404 <c>not_found</c> before they message the bot.</summary>
    private static async Task<IResult> GetSessionAsync(
        HttpContext context, Broker broker, CancellationToken cancellationToken)
    {
        using var _ = Telemetry.SuppressTracing();
        return Results.Json(await broker.SessionAsync(context.User.ToOwner(), cancellationToken));
    }

    /// <summary>
    /// Long poll: returns the session as soon as a capture is pending or the session changes,
    /// or 204 when nothing changed within <see cref="CompanionOptions.CaptureRequestWait"/>.
    /// </summary>
    private static async Task<IResult> WaitForCaptureRequestAsync(
        HttpContext context, int? generation, bool? sharing, Broker broker,
        IOptions<CompanionOptions> options, CancellationToken cancellationToken)
    {
        using var _ = Telemetry.SuppressTracing();
        var session = await broker.WaitForCaptureRequestAsync(
            context.User.ToOwner(), new CompanionState(generation, sharing),
            options.Value.CaptureRequestWait, cancellationToken);
        return session is null ? Results.NoContent() : Results.Json(session);
    }

    /// <summary>Starts or stops sharing for the caller's session.</summary>
    private static async Task<IResult> SetSharingAsync(
        HttpContext context, SharingRequest input, Broker broker, CancellationToken cancellationToken) =>
        Results.Json(await broker.SharingAsync(context.User.ToOwner(), input.Sharing, cancellationToken));

    /// <summary>Accepts one binary JPEG or PNG frame for a pending capture.</summary>
    private static async Task<IResult> UploadFrameAsync(
        HttpContext context, string captureId, Broker broker, CancellationToken cancellationToken)
    {
        AllowFrameSizedBody(context);
        var generation = CaptureGeneration(context.Request);
        var contentType = FrameContentType(context.Request);
        await using var memory = new MemoryStream();
        await context.Request.Body.CopyToAsync(memory, cancellationToken);
        await broker.UploadAsync(
            context.User.ToOwner(), RequestValidation.Uuid(captureId), generation,
            memory.ToArray(), contentType, cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Accepts a base64 screenshot with page text and an optional overview for a pending capture.</summary>
    private static async Task<IResult> UploadPageFrameAsync(
        HttpContext context, string captureId, PageFrameRequest input, Broker broker,
        CancellationToken cancellationToken)
    {
        EnsureBoundedPageFrame(input);
        var (image, overview) = DecodePageFrame(input);
        await broker.UploadAsync(
            context.User.ToOwner(), RequestValidation.Uuid(captureId), input.Generation,
            image, input.ContentType ?? "", cancellationToken, input.PageText, overview);
        return Results.NoContent();
    }

    /// <summary>Logs a browser-side step that the server cannot otherwise observe.</summary>
    private static IResult RecordDiagnostic(
        HttpContext context, DiagnosticRequest input, ILogger<Broker> logger)
    {
        logger.LogInformation(
            "companion_event owner={Owner} event={Event} detail={Detail}",
            SessionStore.OwnerKey(context.User.ToOwner()),
            RequestValidation.Clip(input.Event, 64),
            RequestValidation.Clip(input.Detail, 1000));
        return Results.NoContent();
    }

    /// <summary>Deletes the caller's session and any captured frames.</summary>
    private static async Task<IResult> EndSessionAsync(
        HttpContext context, Broker broker, CancellationToken cancellationToken)
    {
        await broker.EndAsync(context.User.ToOwner(), cancellationToken);
        return Results.NoContent();
    }

    /// <summary>
    /// Anti-forgery check: state-changing requests must carry <c>X-Requested-With: XMLHttpRequest</c>,
    /// which a cross-site form cannot send and which makes Easy Auth answer 401 instead of redirecting.
    /// </summary>
    private static async ValueTask<object?> RequireXmlHttpRequestForPosts(
        EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var request = invocation.HttpContext.Request;
        if (HttpMethods.IsPost(request.Method) &&
            !string.Equals(request.Headers.XRequestedWith, "XMLHttpRequest", StringComparison.Ordinal))
        {
            return Results.Json(
                new ApiError("xhr_required", "X-Requested-With: XMLHttpRequest is required."),
                statusCode: StatusCodes.Status403Forbidden);
        }
        return await next(invocation);
    }

    /// <summary>Raises the body limit for this request to the frame maximum.</summary>
    private static void AllowFrameSizedBody(HttpContext context)
    {
        var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false })
        {
            feature.MaxRequestBodySize = RequestValidation.MaxFrameBytes;
        }
    }

    /// <summary>Reads the capture generation the frame was taken for from <c>X-Capture-Generation</c>.</summary>
    private static int CaptureGeneration(HttpRequest request) =>
        int.TryParse(request.Headers["X-Capture-Generation"].ToString(), out var generation) && generation >= 0
            ? generation
            : throw ApiException.Invalid("X-Capture-Generation must be a nonnegative integer.");

    /// <summary>Returns the frame media type when it is JPEG or PNG.</summary>
    private static string FrameContentType(HttpRequest request) =>
        request.ContentType?.Split(';')[0] is "image/jpeg" or "image/png"
            ? request.ContentType.Split(';')[0]
            : throw ApiException.Invalid("A binary JPEG or PNG body is required.");

    /// <summary>Rejects page frames whose image, overview or text exceed their bounds.</summary>
    private static void EnsureBoundedPageFrame(PageFrameRequest input)
    {
        if (input.Image is null || input.Image.Length > RequestValidation.MaxFrameBytes ||
            input.Overview is { Length: > RequestValidation.MaxFrameBytes } ||
            input.PageText is null || input.PageText.Length > 20000)
        {
            throw ApiException.Invalid("A bounded screenshot and page text are required.");
        }
    }

    /// <summary>Decodes the base64 screenshot and optional overview.</summary>
    private static (byte[] Image, byte[]? Overview) DecodePageFrame(PageFrameRequest input)
    {
        try
        {
            return (Convert.FromBase64String(input.Image!),
                input.Overview is null ? null : Convert.FromBase64String(input.Overview));
        }
        catch (FormatException)
        {
            throw ApiException.Invalid("The screenshot must be valid base64.");
        }
    }
}
