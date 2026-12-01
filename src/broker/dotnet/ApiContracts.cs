using System.Text.Json;

namespace TeamsSupport.Web;

/// <summary>
/// The companion's view of its support session. It deliberately omits the transcript, the
/// Teams conversation reference and command text, which stay internal to the broker.
/// </summary>
public sealed record CompanionSession(
    string Id,
    string Status,
    bool Sharing,
    int Generation,
    bool Busy,
    CompanionCaptureRequest? PendingCapture)
{
    /// <summary>Projects a stored session onto the companion-visible fields.</summary>
    public static CompanionSession From(SupportSession session) => new(
        session.Id,
        session.Status,
        session.Sharing,
        session.Generation,
        session.Commands.Any(command => command.Status is "queued" or "running"),
        session.PendingCapture is null ? null : CompanionCaptureRequest.From(session.PendingCapture));
}

/// <summary>A frame the broker is waiting for the companion to upload.</summary>
public sealed record CompanionCaptureRequest(string Id, int Generation, bool PageTextAllowed)
{
    /// <summary>Page text is only allowed for captures tied to an explicit analysis command.</summary>
    public static CompanionCaptureRequest From(PendingCapture pending) =>
        new(pending.Id, pending.Generation, pending.CommandId is not null);
}

/// <summary>The result of binding a Teams message to the user's support session.</summary>
public sealed record ConversationBinding(string SessionId, string CommandId, bool Duplicate);

/// <summary>Turns sharing on or off for the caller's session.</summary>
public sealed record SharingRequest(bool Sharing);

/// <summary>A browser-side event the companion reports for diagnostics.</summary>
public sealed record DiagnosticRequest(string? Event, string? Detail);

/// <summary>The orchestrator's final reply for a command.</summary>
public sealed record CompleteRequest(string? Text, string? SpecialistResponseId = null);

/// <summary>The orchestrator's failure message for a command.</summary>
public sealed record FailureRequest(string? Message);

/// <summary>The orchestrator's Teams delivery outcome for a command.</summary>
public sealed record DeliveryRequest(string? Status);

/// <summary>A base64 screenshot with optional overview and page text, uploaded by the extension path.</summary>
public sealed record PageFrameRequest(
    int Generation, string? Image, string? ContentType, string? PageText, string? Overview);

/// <summary>The orchestrator's request to bind a Teams message to a support session.</summary>
public sealed record BindRequest(
    string? TenantId,
    string? UserId,
    JsonElement ConversationReference,
    string? ActivityId,
    string? Text,
    bool Analyze = false,
    string? ExpectedSessionId = null);

/// <summary>The sharing state and generation the companion last observed, when it sent them.</summary>
public sealed record CompanionState(int? Generation, bool? Sharing)
{
    /// <summary>True when both values are known and equal to the session's.</summary>
    public bool Matches(CompanionSession session) =>
        Generation == session.Generation && Sharing == session.Sharing;
}
