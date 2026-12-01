using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;

namespace TeamsSupport.Agent;

public interface ISupportOrchestrator
{
    Task<string> AnswerAsync(
        string sessionId,
        string commandId,
        string text,
        JsonElement history,
        bool analyze,
        Func<string, CancellationToken, Task>? onProgress = null,
        CancellationToken cancellationToken = default);
}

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

    public async Task<string> AnswerAsync(
        string sessionId,
        string commandId,
        string text,
        JsonElement history,
        bool analyze,
        Func<string, CancellationToken, Task>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        var managerAgent = new ChatClientAgent(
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

        var advisorAgent = new ChatClientAgent(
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

        string? lastStatus = null;
        async Task ReportProgressAsync(string status, CancellationToken ct = default)
        {
            if (onProgress is null || string.Equals(lastStatus, status, StringComparison.Ordinal))
            {
                return;
            }
            lastStatus = status;
            await onProgress(status, ct);
        }

        if (analyze)
        {
            var directMessages = BuildInputMessages(text, history, analyze: true);
            var prompt = string.Join(
                "\n\n",
                directMessages
                    .Where(m => !string.IsNullOrWhiteSpace(m.Text))
                    .Select(m => $"{m.Role.Value}: {m.Text}"));
            logger.LogInformation(
                "direct_screen_specialist_start session={Session} command={Command}",
                sessionId, commandId);
            await ReportProgressAsync("Capturing your shared browser tab…", cancellationToken);
            var responseBuilder = new StringBuilder();
            await foreach (var evt in screenSpecialistClient.InvokeStreamingAsync(
                sessionId, commandId, prompt, captureAuthorized: true, cancellationToken))
            {
                if (!string.IsNullOrWhiteSpace(evt.StatusUpdate))
                {
                    await ReportProgressAsync(evt.StatusUpdate, cancellationToken);
                }
                if (!string.IsNullOrEmpty(evt.TextDelta))
                {
                    responseBuilder.Append(evt.TextDelta);
                }
            }

            var directResult = responseBuilder.ToString().Trim();
            if (directResult.Length == 0)
            {
                throw new InvalidDataException("The screen specialist returned an empty response.");
            }
            if (directResult.Length > 4000)
            {
                directResult = directResult[..3997] + "...";
            }
            logger.LogInformation(
                "direct_screen_specialist_complete session={Session} command={Command} length={Length}",
                sessionId, commandId, directResult.Length);
            return directResult;
        }

        var captureContext = new TurnCaptureContext(sessionId, commandId, analyze);
        var screenSpecialist = new ResponsesScreenSpecialistAgent(
            screenSpecialistClient, captureContext, ReportProgressAsync);

        var workflow = AgentWorkflowBuilder
            .CreateMagenticBuilderWith(managerAgent)
            .AddParticipants([advisorAgent, screenSpecialist])
            .WithName("TeamsSupportMagentic")
            .WithDescription("Bounded Magentic orchestration across SupportAdvisor and Foundry ScreenSpecialist.")
            .RequirePlanSignoff(false)
            .WithMaxRounds(8)
            .WithMaxStalls(2)
            .WithMaxResets(1)
            .Build();

        var inputMessages = BuildInputMessages(text, history, analyze);
        logger.LogInformation(
            "magentic_run_start session={Session} command={Command} analyze={Analyze}",
            sessionId, commandId, analyze);

        await ReportProgressAsync("Planning response…", cancellationToken);

        await using var run = await InProcessExecution.RunStreamingAsync(
            workflow, inputMessages, cancellationToken: cancellationToken);
        await run.TrySendMessageAsync(new TurnToken(emitEvents: true));

        string? finalAnswer = null;
        var specialistResponses = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        string? lastSpecialist = null;
        var specialistInvoked = false;
        await foreach (var evt in run.WatchStreamAsync(cancellationToken))
        {
            if (evt is ExecutorInvokedEvent invoked)
            {
                logger.LogInformation(
                    "magentic_executor_invoked session={Session} executor={Executor}",
                    sessionId, invoked.ExecutorId);
                if (invoked.ExecutorId.StartsWith("ScreenSpecialist", StringComparison.Ordinal))
                {
                    specialistInvoked = true;
                    await ReportProgressAsync(analyze
                        ? "Capturing your shared browser tab…"
                        : "Checking your previous screen context…", cancellationToken);
                }
                else if (invoked.ExecutorId.StartsWith("SupportAdvisor", StringComparison.Ordinal))
                {
                    specialistInvoked = true;
                    await ReportProgressAsync("Drafting troubleshooting guidance…", cancellationToken);
                }
                else if (specialistInvoked &&
                         invoked.ExecutorId.StartsWith("MagenticOrchestrator", StringComparison.Ordinal))
                {
                    await ReportProgressAsync("Synthesizing final answer…", cancellationToken);
                }
            }
            else if (evt is AgentResponseUpdateEvent update &&
                     !string.IsNullOrWhiteSpace(update.Update.AuthorName) &&
                     !string.Equals(update.Update.AuthorName, "SupportManager", StringComparison.Ordinal) &&
                     !string.IsNullOrWhiteSpace(update.Update.Text))
            {
                var author = update.Update.AuthorName!;
                if (!specialistResponses.TryGetValue(author, out var buffer))
                {
                    buffer = new StringBuilder();
                    specialistResponses[author] = buffer;
                }
                buffer.Append(update.Update.Text);
                lastSpecialist = author;
            }
            else if (evt is WorkflowOutputEvent outputEvent)
            {
                finalAnswer = ExtractOutputText(outputEvent.Data);
            }
        }

        var result = (finalAnswer ?? "").Trim();
        if (IsMagenticTerminationMessage(result) &&
            lastSpecialist is not null &&
            specialistResponses.TryGetValue(lastSpecialist, out var fallback) &&
            fallback.Length > 0)
        {
            logger.LogWarning(
                "magentic_round_limit_fallback session={Session} command={Command} specialist={Specialist}",
                sessionId, commandId, lastSpecialist);
            result = fallback.ToString().Trim();
        }
        if (result.Length == 0)
        {
            throw new InvalidDataException("The orchestration workflow returned no answer.");
        }
        if (result.Length > 4000)
        {
            result = result[..3997] + "...";
        }
        logger.LogInformation(
            "magentic_run_complete session={Session} command={Command} length={Length}",
            sessionId, commandId, result.Length);
        return result;
    }

    internal static List<ChatMessage> BuildInputMessages(
        string text, JsonElement history, bool analyze)
    {
        var messages = new List<ChatMessage>();
        if (history.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in history.EnumerateArray().TakeLast(12))
            {
                var role = item.GetProperty("role").GetString();
                var itemText = item.GetProperty("text").GetString();
                if (string.IsNullOrWhiteSpace(itemText))
                {
                    continue;
                }
                if (role == "user")
                {
                    messages.Add(new ChatMessage(ChatRole.User, itemText));
                }
                else if (role == "assistant")
                {
                    messages.Add(new ChatMessage(ChatRole.Assistant, itemText));
                }
            }
        }

        if (messages.Count > 0 &&
            messages[^1].Role == ChatRole.User &&
            string.Equals(messages[^1].Text, text, StringComparison.Ordinal))
        {
            messages.RemoveAt(messages.Count - 1);
        }

        var turnContext = analyze
            ? "[Screen capture is authorized for this turn. Ask ScreenSpecialist to capture and inspect the shared screen.]\n"
            : "[No new screen capture is authorized for this turn. ScreenSpecialist can answer from its earlier written observations; screenshots are not retained, so suggest /analyze for detail it did not record.]\n";
        messages.Add(new ChatMessage(ChatRole.User, turnContext + text));
        return messages;
    }

    internal static string? ExtractOutputText(object? data)
    {
        if (data is string s)
        {
            return s;
        }
        if (data is ChatMessage single)
        {
            return single.Text;
        }
        if (data is IEnumerable<ChatMessage> list)
        {
            var lastAssistant = list
                .LastOrDefault(m => m.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(m.Text));
            if (lastAssistant is not null)
            {
                return lastAssistant.Text;
            }
            var sb = new StringBuilder();
            foreach (var message in list)
            {
                if (!string.IsNullOrWhiteSpace(message.Text))
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(message.Text);
                }
            }
            return sb.ToString();
        }
        return data?.ToString();
    }

    internal static bool IsMagenticTerminationMessage(string text) =>
        text.StartsWith("Task execution stopped due to", StringComparison.OrdinalIgnoreCase);
}
