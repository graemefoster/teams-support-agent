using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace TeamsSupport.Agent;

public sealed class TurnCaptureContext(string sessionId, string commandId, bool captureAuthorized)
{
    private int _captureConsumed;

    public string SessionId { get; } = sessionId;
    public string CommandId { get; } = commandId;

    public bool TryConsumeCaptureAuthorization() =>
        captureAuthorized && Interlocked.Exchange(ref _captureConsumed, 1) == 0;
}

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

    private static string BuildPrompt(IEnumerable<ChatMessage> messages)
    {
        // Forward only text content from the latest manager/user instruction to the specialist.
        var lastText = messages
            .Select(m => m.Text?.Trim())
            .LastOrDefault(t => !string.IsNullOrWhiteSpace(t));
        return string.IsNullOrWhiteSpace(lastText)
            ? "Inspect the shared screen or summarize what you previously observed."
            : lastText;
    }

    private sealed class SpecialistAgentSession : AgentSession;
}
