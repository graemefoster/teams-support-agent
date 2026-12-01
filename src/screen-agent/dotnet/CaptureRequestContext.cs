using System.Text.Json;

namespace TeamsSupport.ScreenSpecialist;

/// <summary>
/// Capture consent for one support command: the support session and command identifiers and
/// whether the user authorized a screen capture for this turn.
/// </summary>
public sealed record CaptureAuthorization(
    string SessionId,
    string CommandId,
    bool CaptureAuthorized);

/// <summary>
/// Carries the current request's <see cref="CaptureAuthorization"/> through the async call
/// flow, read from <c>X-Support-*</c> headers or the Responses request metadata.
/// </summary>
public static class CaptureRequestContext
{
    public const string SessionIdHeader = "X-Support-Session-Id";
    public const string CommandIdHeader = "X-Support-Command-Id";
    public const string CaptureAuthorizedHeader = "X-Support-Capture-Authorized";

    private static readonly AsyncLocal<CaptureAuthorization?> CurrentValue = new();

    public static CaptureAuthorization? Current => CurrentValue.Value;

    /// <summary>
    /// Sets the current authorization until the returned scope is disposed, then restores the
    /// previous value.
    /// </summary>
    public static IDisposable Push(CaptureAuthorization? authorization)
    {
        var previous = CurrentValue.Value;
        CurrentValue.Value = authorization;
        return new Scope(previous);
    }

    /// <summary>
    /// Reads capture authorization from the <c>X-Support-*</c> headers, or returns
    /// <see langword="null"/> when no identifiers are present.
    /// </summary>
    /// <exception cref="InvalidDataException">The headers carry malformed identifiers.</exception>
    public static CaptureAuthorization? TryReadFromHeaders(IHeaderDictionary headers) =>
        TryParse(
            headers[SessionIdHeader].ToString().Trim(),
            headers[CommandIdHeader].ToString().Trim(),
            headers[CaptureAuthorizedHeader].ToString().Trim());

    /// <summary>
    /// Reads capture authorization from the <c>metadata</c> object of a JSON POST body
    /// (<c>support_session_id</c>, <c>support_command_id</c>, <c>support_capture_authorized</c>).
    /// The body is buffered and rewound so downstream handlers can still read it. Returns
    /// <see langword="null"/> for non-JSON requests, unparseable JSON or missing metadata.
    /// </summary>
    /// <exception cref="InvalidDataException">The metadata carries malformed identifiers.</exception>
    public static async Task<CaptureAuthorization?> TryReadFromMetadataAsync(
        HttpRequest request, CancellationToken cancellationToken)
    {
        if (!IsJsonPost(request))
        {
            return null;
        }

        request.EnableBuffering();
        try
        {
            request.Body.Position = 0;
            using var document = await JsonDocument.ParseAsync(
                request.Body, cancellationToken: cancellationToken);
            return TryReadFromRequestBody(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            request.Body.Position = 0;
        }
    }

    private static bool IsJsonPost(HttpRequest request) =>
        HttpMethods.IsPost(request.Method) &&
        request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Parses capture authorization from the request body's <c>metadata</c> object, if present.
    /// </summary>
    private static CaptureAuthorization? TryReadFromRequestBody(JsonElement body)
    {
        if (!body.TryGetProperty("metadata", out var metadata) ||
            metadata.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return TryParse(
            ReadTrimmedString(metadata, "support_session_id"),
            ReadTrimmedString(metadata, "support_command_id"),
            ReadTrimmedString(metadata, "support_capture_authorized"));
    }

    /// <summary>
    /// Returns the trimmed value of a string property, or an empty string when it is absent
    /// or not a string.
    /// </summary>
    private static string ReadTrimmedString(JsonElement metadata, string propertyName) =>
        metadata.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Trim()
            : "";

    /// <summary>
    /// Builds an authorization from raw identifiers. Returns <see langword="null"/> when no
    /// identifiers were supplied; capture is authorized only for the literal value "true".
    /// </summary>
    /// <exception cref="InvalidDataException">Either identifier is not a GUID.</exception>
    private static CaptureAuthorization? TryParse(
        string rawSession, string rawCommand, string rawAuthorized)
    {
        if (string.IsNullOrEmpty(rawSession) && string.IsNullOrEmpty(rawCommand))
        {
            return null;
        }

        if (!Guid.TryParse(rawSession, out var sessionGuid) ||
            !Guid.TryParse(rawCommand, out var commandGuid))
        {
            throw new InvalidDataException("Invalid capture authorization context.");
        }

        var authorized = string.Equals(
            rawAuthorized, "true", StringComparison.OrdinalIgnoreCase);
        return new CaptureAuthorization(
            sessionGuid.ToString("D"),
            commandGuid.ToString("D"),
            authorized);
    }

    private sealed class Scope(CaptureAuthorization? previous) : IDisposable
    {
        public void Dispose() => CurrentValue.Value = previous;
    }
}
