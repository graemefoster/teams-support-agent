using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;

namespace TeamsSupport.Agent;

/// <summary>Answers one support command, optionally reporting progress while it works.</summary>
public interface ISupportOrchestrator
{
    /// <summary>
    /// Produces the reply for a support command. <paramref name="analyze"/> grants a
    /// fresh screen capture for this turn only.
    /// </summary>
    Task<string> AnswerAsync(
        string sessionId,
        string commandId,
        string text,
        JsonElement history,
        bool analyze,
        Func<string, CancellationToken, Task>? onProgress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Answers support requests either directly through the screen specialist (when capture
/// is authorized) or through a bounded Magentic workflow that coordinates the screen
/// specialist and a general support advisor.
/// </summary>
public sealed class MagenticSupportOrchestrator(
    IChatClient chatClient,
    IScreenSpecialistClient screenSpecialistClient,
    ILogger<MagenticSupportOrchestrator> logger) : ISupportOrchestrator
{
    private const string ManagerInstructions =
        """
        You coordinate two support specialists for a personal Teams IT support chat:
        - ScreenSpecialist: inspects the user's shared browser tab when capture is authorized
          for this turn, and answers follow-up questions from its earlier written observations (it keeps no screenshots).
        - SupportAdvisor: provides concise IT troubleshooting steps, CLI/search commands, and
          general technical guidance without needing screen access.

        Rules:
        - If the user explicitly requested screen analysis (/analyze or "analyze my screen") OR asks
          a question about what was visible on their screen/tab, delegate to ScreenSpecialist first.
        - Once ScreenSpecialist answers a screen-inspection or follow-up question, mark the request
          satisfied immediately and synthesize the final response. Do not call SupportAdvisor just
          to restate or verify what ScreenSpecialist already answered, and do not loop between
          specialists.
        - Only call SupportAdvisor after ScreenSpecialist if the user explicitly needs additional
          non-screen troubleshooting steps that ScreenSpecialist did not already provide.
        - If the user asks a general technical question unrelated to the screen, delegate once to
          SupportAdvisor and then mark the request satisfied.
        - Keep the final response concise, practical, and under 3,500 characters.
        - Never claim you clicked, typed, ran commands, or changed settings on the user's device.
        - Do not ask for passwords, tokens, or recovery codes.
        """;

    private const string AdvisorInstructions =
        """
        You are the Support Advisor for a personal Teams IT support chat.
        Give clear, concise, practical troubleshooting steps or commands.
        You do not have direct access to screenshots; rely on text observations from the
        conversation and ScreenSpecialist when available.
        You cannot click, type, execute commands, or change settings on the user's device.
        Do not ask for passwords, recovery codes, or other secrets.
        """;

    private const int MaxReplyLength = 4000;

    /// <inheritdoc />
    public async Task<string> AnswerAsync(
        string sessionId,
        string commandId,
        string text,
        JsonElement history,
        bool analyze,
        Func<string, CancellationToken, Task>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        var progress = new DistinctProgress(onProgress);
        return analyze
            ? await AnswerWithScreenSpecialistAsync(
                sessionId, commandId, text, history, progress, cancellationToken)
            : await AnswerWithMagenticWorkflowAsync(
                sessionId, commandId, text, history, analyze, progress, cancellationToken);
    }

    /// <summary>
    /// Sends an explicitly authorized capture request straight to the screen specialist,
    /// bypassing the manager so the capture happens exactly once.
    /// </summary>
    private async Task<string> AnswerWithScreenSpecialistAsync(
        string sessionId,
        string commandId,
        string text,
        JsonElement history,
        DistinctProgress progress,
        CancellationToken cancellationToken)
    {
        var prompt = BuildTranscriptPrompt(BuildInputMessages(text, history, analyze: true));
        logger.LogInformation(
            "direct_screen_specialist_start session={Session} command={Command}",
            sessionId, commandId);
        await progress.ReportAsync("Capturing your shared browser tab…", cancellationToken);
        var directResult = await StreamScreenSpecialistAsync(
            sessionId, commandId, prompt, progress, cancellationToken);
        if (directResult.Length == 0)
        {
            throw new InvalidDataException("The screen specialist returned an empty response.");
        }
        directResult = TruncateReply(directResult);
        logger.LogInformation(
            "direct_screen_specialist_complete session={Session} command={Command} length={Length}",
            sessionId, commandId, directResult.Length);
        return directResult;
    }

    /// <summary>Flattens chat messages into a "role: text" transcript for the specialist.</summary>
    private static string BuildTranscriptPrompt(IEnumerable<ChatMessage> messages) =>
        string.Join(
            "\n\n",
            messages
                .Where(m => !string.IsNullOrWhiteSpace(m.Text))
                .Select(m => $"{m.Role.Value}: {m.Text}"));

    /// <summary>Streams a capture-authorized specialist response, forwarding status updates, and returns the trimmed text.</summary>
    private async Task<string> StreamScreenSpecialistAsync(
        string sessionId,
        string commandId,
        string prompt,
        DistinctProgress progress,
        CancellationToken cancellationToken)
    {
        var responseBuilder = new StringBuilder();
        await foreach (var evt in screenSpecialistClient.InvokeStreamingAsync(
            sessionId, commandId, prompt, captureAuthorized: true, cancellationToken))
        {
            if (!string.IsNullOrWhiteSpace(evt.StatusUpdate))
            {
                await progress.ReportAsync(evt.StatusUpdate, cancellationToken);
            }
            if (!string.IsNullOrEmpty(evt.TextDelta))
            {
                responseBuilder.Append(evt.TextDelta);
            }
        }
        return responseBuilder.ToString().Trim();
    }

    /// <summary>
    /// Runs the Magentic workflow over the conversation and returns its final answer,
    /// falling back to the last specialist's reply if the workflow hit its round limit.
    /// </summary>
    private async Task<string> AnswerWithMagenticWorkflowAsync(
        string sessionId,
        string commandId,
        string text,
        JsonElement history,
        bool analyze,
        DistinctProgress progress,
        CancellationToken cancellationToken)
    {
        var workflow = BuildWorkflow(sessionId, commandId, analyze, progress);
        var inputMessages = BuildInputMessages(text, history, analyze);
        logger.LogInformation(
            "magentic_run_start session={Session} command={Command} analyze={Analyze}",
            sessionId, commandId, analyze);
        await progress.ReportAsync("Planning response…", cancellationToken);
        var transcript = await RunWorkflowAsync(
            workflow, inputMessages, sessionId, analyze, progress, cancellationToken);
        var result = SelectFinalAnswer(transcript, sessionId, commandId);
        if (result.Length == 0)
        {
            throw new InvalidDataException("The orchestration workflow returned no answer.");
        }
        result = TruncateReply(result);
        logger.LogInformation(
            "magentic_run_complete session={Session} command={Command} length={Length}",
            sessionId, commandId, result.Length);
        return result;
    }

    /// <summary>Builds the bounded Magentic workflow: manager plus advisor and screen specialist participants.</summary>
    private Workflow BuildWorkflow(
        string sessionId, string commandId, bool analyze, DistinctProgress progress)
    {
        var captureContext = new TurnCaptureContext(sessionId, commandId, analyze);
        var screenSpecialist = new ResponsesScreenSpecialistAgent(
            screenSpecialistClient, captureContext, progress.ReportAsync);
        return AgentWorkflowBuilder
            .CreateMagenticBuilderWith(CreateManagerAgent())
            .AddParticipants([CreateAdvisorAgent(), screenSpecialist])
            .WithName("TeamsSupportMagentic")
            .WithDescription("Bounded Magentic orchestration across SupportAdvisor and Foundry ScreenSpecialist.")
            .RequirePlanSignoff(false)
            .WithMaxRounds(8)
            .WithMaxStalls(2)
            .WithMaxResets(1)
            .Build();
    }

    private ChatClientAgent CreateManagerAgent() => new(
        chatClient,
        new ChatClientAgentOptions
        {
            Name = "SupportManager",
            Description = "Coordinates ScreenSpecialist and SupportAdvisor to answer the user's support request.",
            ChatOptions = new ChatOptions
            {
                Instructions = ManagerInstructions,
                MaxOutputTokens = 1400,
            },
        });

    private ChatClientAgent CreateAdvisorAgent() => new(
        chatClient,
        new ChatClientAgentOptions
        {
            Name = "SupportAdvisor",
            Description = "Provides general IT troubleshooting guidance, commands, and next steps.",
            ChatOptions = new ChatOptions
            {
                Instructions = AdvisorInstructions,
                MaxOutputTokens = 1200,
            },
        });

    /// <summary>Executes the workflow, reporting progress per executor and collecting specialist output and the final answer.</summary>
    private async Task<WorkflowTranscript> RunWorkflowAsync(
        Workflow workflow,
        List<ChatMessage> inputMessages,
        string sessionId,
        bool analyze,
        DistinctProgress progress,
        CancellationToken cancellationToken)
    {
        await using var run = await InProcessExecution.RunStreamingAsync(
            workflow, inputMessages, cancellationToken: cancellationToken);
        await run.TrySendMessageAsync(new TurnToken(emitEvents: true));
        var transcript = new WorkflowTranscript();
        await foreach (var evt in run.WatchStreamAsync(cancellationToken))
        {
            switch (evt)
            {
                case ExecutorInvokedEvent invoked:
                    await OnExecutorInvokedAsync(invoked, transcript, sessionId, analyze, progress, cancellationToken);
                    break;
                case AgentResponseUpdateEvent update when WorkflowTranscript.IsSpecialistUpdate(update.Update):
                    transcript.RecordSpecialistUpdate(update.Update);
                    break;
                case WorkflowOutputEvent outputEvent:
                    transcript.FinalAnswer = ExtractOutputText(outputEvent.Data);
                    break;
            }
        }
        return transcript;
    }

    /// <summary>Logs an executor invocation and reports the matching user-facing progress status.</summary>
    private async Task OnExecutorInvokedAsync(
        ExecutorInvokedEvent invoked,
        WorkflowTranscript transcript,
        string sessionId,
        bool analyze,
        DistinctProgress progress,
        CancellationToken cancellationToken)
    {
        logger.LogInformation(
            "magentic_executor_invoked session={Session} executor={Executor}",
            sessionId, invoked.ExecutorId);
        if (invoked.ExecutorId.StartsWith("ScreenSpecialist", StringComparison.Ordinal))
        {
            transcript.SpecialistInvoked = true;
            await progress.ReportAsync(analyze
                ? "Capturing your shared browser tab…"
                : "Checking your previous screen context…", cancellationToken);
        }
        else if (invoked.ExecutorId.StartsWith("SupportAdvisor", StringComparison.Ordinal))
        {
            transcript.SpecialistInvoked = true;
            await progress.ReportAsync("Drafting troubleshooting guidance…", cancellationToken);
        }
        else if (transcript.SpecialistInvoked &&
                 invoked.ExecutorId.StartsWith("MagenticOrchestrator", StringComparison.Ordinal))
        {
            await progress.ReportAsync("Synthesizing final answer…", cancellationToken);
        }
    }

    /// <summary>
    /// Returns the workflow's final answer, or the last specialist's reply when the
    /// workflow stopped with a Magentic termination message instead of an answer.
    /// </summary>
    private string SelectFinalAnswer(WorkflowTranscript transcript, string sessionId, string commandId)
    {
        var result = (transcript.FinalAnswer ?? "").Trim();
        if (IsMagenticTerminationMessage(result) &&
            transcript.LastSpecialistReply() is { Length: > 0 } fallback)
        {
            logger.LogWarning(
                "magentic_round_limit_fallback session={Session} command={Command} specialist={Specialist}",
                sessionId, commandId, transcript.LastSpecialist);
            result = fallback.Trim();
        }
        return result;
    }

    private static string TruncateReply(string reply) =>
        reply.Length > MaxReplyLength ? reply[..(MaxReplyLength - 3)] + "..." : reply;

    /// <summary>
    /// Builds the workflow input: the last 12 user/assistant history turns (without a
    /// trailing duplicate of the current message) followed by the current message,
    /// prefixed with a note stating whether screen capture is authorized for this turn.
    /// </summary>
    internal static List<ChatMessage> BuildInputMessages(
        string text, JsonElement history, bool analyze)
    {
        var messages = ReadHistory(history);
        RemoveTrailingDuplicate(messages, text);
        messages.Add(new ChatMessage(ChatRole.User, CaptureAuthorizationNote(analyze) + text));
        return messages;
    }

    /// <summary>Converts the most recent 12 broker history items into chat messages, skipping blank or unknown-role items.</summary>
    private static List<ChatMessage> ReadHistory(JsonElement history)
    {
        var messages = new List<ChatMessage>();
        if (history.ValueKind != JsonValueKind.Array)
        {
            return messages;
        }
        foreach (var item in history.EnumerateArray().TakeLast(12))
        {
            var role = item.GetProperty("role").GetString() switch
            {
                "user" => ChatRole.User,
                "assistant" => ChatRole.Assistant,
                _ => (ChatRole?)null,
            };
            var itemText = item.GetProperty("text").GetString();
            if (role is not null && !string.IsNullOrWhiteSpace(itemText))
            {
                messages.Add(new ChatMessage(role.Value, itemText));
            }
        }
        return messages;
    }

    /// <summary>Drops the last history message if it is the current user message, which the broker may already have recorded.</summary>
    private static void RemoveTrailingDuplicate(List<ChatMessage> messages, string text)
    {
        if (messages.Count > 0 &&
            messages[^1].Role == ChatRole.User &&
            string.Equals(messages[^1].Text, text, StringComparison.Ordinal))
        {
            messages.RemoveAt(messages.Count - 1);
        }
    }

    private static string CaptureAuthorizationNote(bool analyze) => analyze
        ? "[Screen capture is authorized for this turn. Ask ScreenSpecialist to capture and inspect the shared screen.]\n"
        : "[No new screen capture is authorized for this turn. ScreenSpecialist can answer from its earlier written observations; screenshots are not retained, so suggest /analyze for detail it did not record.]\n";

    /// <summary>
    /// Extracts answer text from workflow output: a string, a message, or the last
    /// non-empty assistant message in a list (else all message texts joined by lines).
    /// </summary>
    internal static string? ExtractOutputText(object? data) => data switch
    {
        string s => s,
        ChatMessage single => single.Text,
        IEnumerable<ChatMessage> list => LastAssistantText(list) ?? JoinMessageTexts(list),
        _ => data?.ToString(),
    };

    private static string? LastAssistantText(IEnumerable<ChatMessage> messages) =>
        messages
            .LastOrDefault(m => m.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(m.Text))?
            .Text;

    private static string JoinMessageTexts(IEnumerable<ChatMessage> messages)
    {
        var sb = new StringBuilder();
        foreach (var message in messages.Where(m => !string.IsNullOrWhiteSpace(m.Text)))
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(message.Text);
        }
        return sb.ToString();
    }

    /// <summary>Returns whether the text is Magentic's built-in "stopped" message rather than a real answer.</summary>
    internal static bool IsMagenticTerminationMessage(string text) =>
        text.StartsWith("Task execution stopped due to", StringComparison.OrdinalIgnoreCase);

    /// <summary>Forwards progress statuses to the caller, suppressing consecutive duplicates.</summary>
    private sealed class DistinctProgress(Func<string, CancellationToken, Task>? onProgress)
    {
        private string? _lastStatus;

        public async Task ReportAsync(string status, CancellationToken cancellationToken = default)
        {
            if (onProgress is null || string.Equals(_lastStatus, status, StringComparison.Ordinal))
            {
                return;
            }
            _lastStatus = status;
            await onProgress(status, cancellationToken);
        }
    }

    /// <summary>Accumulates what a workflow run produced: per-specialist streamed text and the final output.</summary>
    private sealed class WorkflowTranscript
    {
        private readonly Dictionary<string, StringBuilder> _specialistResponses = new(StringComparer.Ordinal);

        public string? FinalAnswer { get; set; }
        public string? LastSpecialist { get; private set; }
        public bool SpecialistInvoked { get; set; }

        /// <summary>
        /// Returns whether the update is non-empty text from a named participant other than
        /// the manager. Other updates are treated as ordinary workflow output.
        /// </summary>
        public static bool IsSpecialistUpdate(AgentResponseUpdate update) =>
            !string.IsNullOrWhiteSpace(update.AuthorName) &&
            !string.Equals(update.AuthorName, "SupportManager", StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(update.Text);

        /// <summary>Appends streamed text from a specialist (see <see cref="IsSpecialistUpdate"/>).</summary>
        public void RecordSpecialistUpdate(AgentResponseUpdate update)
        {
            var author = update.AuthorName!;
            if (!_specialistResponses.TryGetValue(author, out var buffer))
            {
                buffer = new StringBuilder();
                _specialistResponses[author] = buffer;
            }
            buffer.Append(update.Text);
            LastSpecialist = author;
        }

        public string? LastSpecialistReply() =>
            LastSpecialist is not null && _specialistResponses.TryGetValue(LastSpecialist, out var reply)
                ? reply.ToString()
                : null;
    }
}
