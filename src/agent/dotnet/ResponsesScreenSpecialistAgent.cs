using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace TeamsSupport.Agent;

/// <summary>
/// Per-turn capture consent: when the user authorized a capture for this turn, exactly
/// one specialist call may consume it.
/// </summary>
public sealed class TurnCaptureContext(string sessionId, string commandId, bool captureAuthorized)
{
    private int _captureConsumed;

    public string SessionId { get; } = sessionId;
    public string CommandId { get; } = commandId;

    /// <summary>Returns true once, for the first caller, when capture was authorized for this turn.</summary>
    public bool TryConsumeCaptureAuthorization() =>
        captureAuthorized && Interlocked.Exchange(ref _captureConsumed, 1) == 0;
}

/// <summary>
/// Magentic workflow participant that forwards the latest instruction to the Foundry
/// screen specialist, consuming the turn's capture consent at most once.
/// </summary>
public sealed class ResponsesScreenSpecialistAgent(
    IScreenSpecialistClient client,
    TurnCaptureContext captureContext,
    Func<string, CancellationToken, Task>? onProgress = null) : AIAgent
{
    public override string Name => "ScreenSpecialist";

    public override string Description =>
        "Foundry-hosted screen specialist with a persistent Responses conversation. " +
        "Captures a fresh screenshot when the user explicitly authorized analysis for this turn, " +
        "and answers follow-up questions from its earlier written observations (screenshots are not retained).";

    protected override ValueTask<AgentSession> CreateSessionCoreAsync(
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<AgentSession>(new SpecialistAgentSession());

    protected override ValueTask<JsonElement> SerializeSessionCoreAsync(
        AgentSession session,
        JsonSerializerOptions? jsonSerializerOptions = null,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(JsonSerializer.SerializeToElement(new { }, jsonSerializerOptions));

    protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
        JsonElement serializedState,
        JsonSerializerOptions? jsonSerializerOptions = null,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<AgentSession>(new SpecialistAgentSession());

    /// <summary>Calls the specialist and returns its full reply as one assistant message.</summary>
    protected override async Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var prompt = BuildPrompt(messages);
        var captureNow = captureContext.TryConsumeCaptureAuthorization();
        var reply = await client.InvokeAsync(
            captureContext.SessionId,
            captureContext.CommandId,
            prompt,
            captureNow,
            cancellationToken);

        var assistantMessage = new ChatMessage(ChatRole.Assistant, reply)
        {
            AuthorName = Name,
        };
        return new AgentResponse(assistantMessage);
    }

    /// <summary>Streams the specialist's reply, forwarding its status updates as progress.</summary>
    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? session = null,
        AgentRunOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var prompt = BuildPrompt(messages);
        var captureNow = captureContext.TryConsumeCaptureAuthorization();
        await foreach (var evt in client.InvokeStreamingAsync(
            captureContext.SessionId,
            captureContext.CommandId,
            prompt,
            captureNow,
            cancellationToken))
        {
            if (!string.IsNullOrWhiteSpace(evt.StatusUpdate) && onProgress is not null)
            {
                await onProgress(evt.StatusUpdate, cancellationToken);
            }

            if (!string.IsNullOrEmpty(evt.TextDelta))
            {
                yield return new AgentResponseUpdate(ChatRole.Assistant, evt.TextDelta)
                {
                    AuthorName = Name,
                };
            }
        }
    }

    /// <summary>
    /// Forwards only the text of the latest non-empty manager/user instruction, with a
    /// default instruction when there is none.
    /// </summary>
    private static string BuildPrompt(IEnumerable<ChatMessage> messages)
    {
        var lastText = messages
            .Select(m => m.Text?.Trim())
            .LastOrDefault(t => !string.IsNullOrWhiteSpace(t));
        return string.IsNullOrWhiteSpace(lastText)
            ? "Inspect the shared screen or summarize what you previously observed."
            : lastText;
    }

    private sealed class SpecialistAgentSession : AgentSession;
}
