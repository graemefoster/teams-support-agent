using System.Text.Json;

namespace TeamsSupport.ScreenSpecialist;

public sealed record CaptureAuthorization(
    string SessionId,
    string CommandId,
    bool CaptureAuthorized);

public static class CaptureRequestContext
{
    public const string SessionIdHeader = "X-Support-Session-Id";
    public const string CommandIdHeader = "X-Support-Command-Id";
    public const string CaptureAuthorizedHeader = "X-Support-Capture-Authorized";

    private static readonly AsyncLocal<CaptureAuthorization?> CurrentValue = new();

    public static CaptureAuthorization? Current => CurrentValue.Value;

    public static IDisposable Push(CaptureAuthorization? authorization)
    {
        var previous = CurrentValue.Value;
        CurrentValue.Value = authorization;
        return new Scope(previous);
    }

    public static CaptureAuthorization? TryReadFromHeaders(IHeaderDictionary headers) =>
        TryParse(
            headers[SessionIdHeader].ToString().Trim(),
            headers[CommandIdHeader].ToString().Trim(),
            headers[CaptureAuthorizedHeader].ToString().Trim());

    public static async Task<CaptureAuthorization?> TryReadFromMetadataAsync(
        HttpRequest request, CancellationToken cancellationToken)
    {
        if (!HttpMethods.IsPost(request.Method) ||
            request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
        {
            return null;
        }

        request.EnableBuffering();
        try
        {
            request.Body.Position = 0;
            using var document = await JsonDocument.ParseAsync(
                request.Body, cancellationToken: cancellationToken);
            if (!document.RootElement.TryGetProperty("metadata", out var metadata) ||
                metadata.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var rawSession = metadata.TryGetProperty("support_session_id", out var s) && s.ValueKind == JsonValueKind.String
                ? s.GetString()!.Trim() : "";
            var rawCommand = metadata.TryGetProperty("support_command_id", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString()!.Trim() : "";
            var rawAuthorized = metadata.TryGetProperty("support_capture_authorized", out var a) && a.ValueKind == JsonValueKind.String
                ? a.GetString()!.Trim() : "";
            return TryParse(rawSession, rawCommand, rawAuthorized);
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
