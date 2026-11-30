using System.Text.Json;
using System.Text.Json.Serialization;

namespace TeamsSupport.Web;

public sealed record SessionEvent(
    string Id,
    string Role,
    string Text,
    string Source,
    DateTimeOffset CreatedAt);

public sealed class Command
{
    public required string Id { get; init; }
    public required string RequestId { get; init; }
    public required string Text { get; init; }
    public required bool Analyze { get; init; }
    public string Origin { get; init; } = "teams";
    public required int Generation { get; init; }
    public string Status { get; set; } = "queued";
    public string Delivery { get; set; } = "pending";
}

public sealed record PendingCapture(string Id, int Generation, string? CommandId = null);

public sealed class GraphPostRequest
{
    public required string Id { get; init; }
    public string Status { get; set; } = "pending";
    public required long ExpiresAt { get; init; }
    public required int Generation { get; init; }
}

public sealed class SupportSession
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string UserId { get; init; }
    public string Status { get; init; } = "active";
    public bool Sharing { get; set; }
    public bool Paired { get; set; }
    public int Generation { get; set; }
    public List<SessionEvent> Events { get; init; } = [];
    public List<Command> Commands { get; init; } = [];
    public required JsonElement ConversationReference { get; set; }
    public string? PairingHash { get; set; }
    public long? PairingExpires { get; set; }
    public PendingCapture? PendingCapture { get; set; }
    public GraphPostRequest? GraphPostRequest { get; set; }
    public string? GraphPostError { get; set; }
}

public sealed record StoredSession(SupportSession Session, string ETag);
public sealed record Owner(string TenantId, string UserId, string? SessionId = null);
public sealed record Frame(byte[] Bytes, string Type, string? PageText = null, byte[]? Overview = null);

public sealed class ApiException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;

    public static ApiException Missing() => new(404, "not_found", "No active session or request was found.");
    public static ApiException Conflict(string message) => new(409, "conflict", message);
    public static ApiException Invalid(string message) => new(400, "invalid_request", message);
}

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
