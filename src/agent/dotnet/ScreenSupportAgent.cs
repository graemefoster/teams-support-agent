using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Builder.State;
using Microsoft.Agents.Core.Models;

namespace TeamsSupport.Agent;

/// <summary>
/// Teams-facing agent that validates each personal-chat message, binds it to a broker
/// support session and either returns the companion sharing card or answers through
/// the support orchestrator with fenced delivery.
/// </summary>
public sealed partial class ScreenSupportAgent : AgentApplication
{
    private const string AnalysisFailureMessage =
        "I couldn't complete that request because the support service encountered an error. Please try again.";
    private static readonly TimeSpan ActivityDeduplicationWindow = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seenActivities = new(StringComparer.Ordinal);
    private const string CaptureTimeoutMessage =
        "The screenshot timed out. Make sure the support companion window is open and sharing, then try again.";
    private const string ContentBlockedMessage =
        "I couldn't analyse that page because Azure's content safety filter blocked it. Try a different page, or describe the problem in text.";
    private const string AnalyzeCardPrompt =
        "/analyze Please inspect the current screen and help with the visible issue.";
    private const int MaxMessageLength = 4000;
    private readonly AgentSettings _settings;
    private readonly BrokerClient _broker;
    private readonly ISupportOrchestrator _orchestrator;
    private readonly ScreenConversationStore _conversations;
    private readonly ILogger<ScreenSupportAgent> _logger;

    public ScreenSupportAgent(
        AgentApplicationOptions options,
        AgentSettings settings,
        BrokerClient broker,
        ISupportOrchestrator orchestrator,
        ScreenConversationStore conversations,
        ILogger<ScreenSupportAgent> logger) : base(options)
    {
        _settings = settings;
        _broker = broker;
        _orchestrator = orchestrator;
        _conversations = conversations;
        _logger = logger;
        OnActivity(ActivityTypes.Message, OnMessageAsync);
        OnTurnError(OnErrorAsync);
    }

    /// <summary>
    /// Returns whether the message (or its card submit payload) explicitly asks for a
    /// fresh screen capture; only explicit requests grant capture consent.
    /// </summary>
    public static bool CaptureRequested(string text, JsonElement? value = null)
    {
        if (value is { ValueKind: JsonValueKind.Object } element &&
            element.TryGetProperty("action", out var action) &&
            action.GetString() == "analyze")
        {
            return true;
        }
        var normalized = text.Trim().ToLowerInvariant();
        return normalized.StartsWith("/analyze", StringComparison.Ordinal) ||
               normalized.StartsWith("/analyse", StringComparison.Ordinal) ||
               normalized.StartsWith("analyze my screen", StringComparison.Ordinal) ||
               normalized.StartsWith("analyse my screen", StringComparison.Ordinal) ||
               normalized.StartsWith("look at my screen", StringComparison.Ordinal) ||
               normalized.StartsWith("inspect my screen", StringComparison.Ordinal);
    }

    /// <summary>
    /// Delivery fence: a reply may be sent only while the command is in the expected
    /// state, still pending delivery and, for capture commands, not superseded by a
    /// newer capture generation.
    /// </summary>
    public static bool DeliveryAllowed(
        JsonElement command, string expectedStatus = "done") =>
        command.GetProperty("status").GetString() == expectedStatus &&
        command.GetProperty("delivery").GetString() == "pending" &&
        (!command.GetProperty("analyze").GetBoolean() ||
         command.GetProperty("generation").GetInt32() ==
         command.GetProperty("currentGeneration").GetInt32());

    /// <summary>Builds the companion URL that carries the pairing code in its fragment.</summary>
    public static Uri CompanionLink(Uri publicUrl, string pairingCode) =>
        new(publicUrl, $"/#pair={Uri.EscapeDataString(pairingCode)}");

    /// <summary>
    /// Handles an incoming Teams message: de-duplicates, validates the sender and channel,
    /// binds the message to a broker command, then either sends the sharing card or
    /// processes the support request.
    /// </summary>
    private async Task OnMessageAsync(
        ITurnContext turnContext,
        ITurnState turnState,
        CancellationToken cancellationToken)
    {
        var activity = turnContext.Activity;
        if (IsDuplicateActivity(activity))
        {
            return;
        }
        var value = JsonSerializer.SerializeToElement(activity.Value ?? new { }, JsonOptions);
        if (await ValidateSenderAsync(turnContext, value, cancellationToken) is not { } sender ||
            await RejectImageAttachmentsAsync(turnContext, cancellationToken))
        {
            return;
        }
        var text = ResolveCommandText(activity, value);
        if (text.Length > MaxMessageLength)
        {
            await turnContext.SendActivityAsync(
                "Please keep each support message under 4,000 characters.",
                cancellationToken: cancellationToken);
            return;
        }
        if (await BindCommandAsync(turnContext, sender, text, value, cancellationToken) is not { } binding ||
            binding.GetProperty("duplicate").GetBoolean())
        {
            return;
        }
        await RouteBoundCommandAsync(turnContext, binding, text, cancellationToken);
    }

    /// <summary>Returns true (and logs) when this activity ID was already handled recently.</summary>
    private bool IsDuplicateActivity(IActivity activity)
    {
        if (string.IsNullOrEmpty(activity.Id) || TryRecordActivity(activity.Id))
        {
            return false;
        }
        _logger.LogInformation("duplicate_activity_ignored activity={ActivityId}", activity.Id);
        return true;
    }

    /// <summary>
    /// Validates tenant, user and conversation, including the bound session for analyze
    /// card submits. Replies to the user and returns null when the message is rejected.
    /// </summary>
    private async Task<ValidatedSender?> ValidateSenderAsync(
        ITurnContext turnContext, JsonElement value, CancellationToken cancellationToken)
    {
        var activity = turnContext.Activity;
        try
        {
            ChannelValidation.ValidateIdentity(activity, _settings.TenantId);
            JsonElement? boundSession = null;
            if (Action(value) == "analyze")
            {
                boundSession = await LoadCardSessionAsync(turnContext, value, cancellationToken);
                if (boundSession is null)
                {
                    return null;
                }
            }
            var userId = ChannelValidation.Validate(activity, _settings.TenantId, boundSession);
            return new ValidatedSender(userId, boundSession);
        }
        catch (InvalidDataException error)
        {
            await RejectChannelAsync(turnContext, value, error, cancellationToken);
            return null;
        }
    }

    /// <summary>
    /// Loads the broker session referenced by an analyze card. Replies with a refresh hint
    /// and returns null when the card has no valid session ID or the session has ended.
    /// </summary>
    private async Task<JsonElement?> LoadCardSessionAsync(
        ITurnContext turnContext, JsonElement value, CancellationToken cancellationToken)
    {
        var sessionId = StringProperty(value, "sessionId");
        if (!Guid.TryParse(sessionId, out _))
        {
            _logger.LogWarning(
                "card_rejected reason=missing_session_binding");
            await turnContext.SendActivityAsync(
                "This card is out of date. Send /share to get a fresh sharing card.",
                cancellationToken: cancellationToken);
            return null;
        }
        try
        {
            return await _broker.GetAsync(
                $"/internal/sessions/{sessionId}", cancellationToken);
        }
        catch (BrokerException error)
            when (error.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogWarning(
                "card_rejected reason=session_not_found");
            await turnContext.SendActivityAsync(
                "This sharing session has ended. Send /share to start a new one.",
                cancellationToken: cancellationToken);
            return null;
        }
    }

    /// <summary>Logs a channel validation failure with non-sensitive context and tells the user what is supported.</summary>
    private async Task RejectChannelAsync(
        ITurnContext turnContext, JsonElement value, InvalidDataException error, CancellationToken cancellationToken)
    {
        var activity = turnContext.Activity;
        var channel = activity.ChannelId.ToString();
        _logger.LogWarning(
            "channel_rejected reason={Reason} channel={Channel} conversation_type={ConversationType} sender_aad_present={SenderPresent} card_analyze={CardAnalyze}",
            error.Message,
            channel[..Math.Min(channel.Length, 32)],
            activity.Conversation?.ConversationType,
            !string.IsNullOrEmpty(activity.From?.AadObjectId),
            Action(value) == "analyze");
        await turnContext.SendActivityAsync(
            "This app supports signed-in users in this tenant's personal Teams chats.",
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Screenshots must flow through the consented companion, so pasted images and file
    /// uploads are refused. Returns true when the message was rejected.
    /// </summary>
    private static async Task<bool> RejectImageAttachmentsAsync(
        ITurnContext turnContext, CancellationToken cancellationToken)
    {
        var hasImage = (turnContext.Activity.Attachments ?? []).Any(attachment =>
            attachment.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true ||
            attachment.ContentType == "application/vnd.microsoft.teams.file.download.info");
        if (hasImage)
        {
            await turnContext.SendActivityAsync(
                "Screenshots are supported only through the secure sharing companion. Send /share, start sharing, then send /analyze in Teams.",
                cancellationToken: cancellationToken);
        }
        return hasImage;
    }

    /// <summary>
    /// Returns the command text: the analyze prompt for card submits, otherwise the trimmed
    /// message text, defaulting to <c>/start</c> when empty.
    /// </summary>
    private static string ResolveCommandText(IActivity activity, JsonElement value)
    {
        if (Action(value) == "analyze")
        {
            return AnalyzeCardPrompt;
        }
        var text = (activity.Text ?? "").Trim();
        return string.IsNullOrEmpty(text) ? "/start" : text;
    }

    /// <summary>
    /// Asks the broker to bind this message to the user's support session as a new command.
    /// Replies and returns null when the session is full or the request is too large.
    /// </summary>
    private async Task<JsonElement?> BindCommandAsync(
        ITurnContext turnContext,
        ValidatedSender sender,
        string text,
        JsonElement value,
        CancellationToken cancellationToken)
    {
        var activity = turnContext.Activity;
        var conversationReference = sender.BoundSession?.GetProperty("conversationReference") ??
            JsonSerializer.SerializeToElement(activity.GetConversationReference(), JsonOptions);
        try
        {
            return await _broker.PostAsync("/internal/bind", new
            {
                tenantId = _settings.TenantId,
                userId = sender.UserId,
                conversationReference,
                activityId = activity.Id,
                text,
                analyze = CaptureRequested(text, value),
                expectedSessionId = sender.BoundSession?.GetProperty("id").GetString(),
            }, cancellationToken);
        }
        catch (BrokerException error) when (error.StatusCode == HttpStatusCode.RequestEntityTooLarge)
        {
            await turnContext.SendActivityAsync(
                "The support session is full or the request is too large. " +
                "Select End session in the companion, then send /share to start a new session.",
                cancellationToken: cancellationToken);
            return null;
        }
    }

    /// <summary>Sends the sharing card for start/share commands; otherwise processes the support request.</summary>
    private async Task RouteBoundCommandAsync(
        ITurnContext turnContext, JsonElement binding, string text, CancellationToken cancellationToken)
    {
        var session = binding.GetProperty("sessionId").GetString()!;
        var command = binding.GetProperty("commandId").GetString()!;
        if (IsShareCommand(text))
        {
            var pairingCode = binding.GetProperty("pairingCode").GetString();
            await SendSharingCardAsync(turnContext, session, pairingCode!, cancellationToken);
            await CompleteShareCommandAsync(session, command, cancellationToken);
            return;
        }
        await ProcessAsync(session, command, turnContext, cancellationToken);
    }

    private static bool IsShareCommand(string text) =>
        text.Equals("/start", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("/share", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("start", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("share", StringComparison.OrdinalIgnoreCase);

    /// <summary>Sends the adaptive card that opens the companion and submits analyze requests for this session.</summary>
    private async Task SendSharingCardAsync(
        ITurnContext turnContext, string sessionId, string pairingCode, CancellationToken cancellationToken)
    {
        var link = CompanionLink(_settings.PublicUrl, pairingCode).AbsoluteUri;
        await turnContext.SendActivityAsync(new Activity
        {
            Type = ActivityTypes.Message,
            Attachments =
            [
                new Attachment
                {
                    ContentType =
                        "application/vnd.microsoft.card.adaptive",
                    Content = BuildSharingCard(link, sessionId),
                },
            ],
        }, cancellationToken);
    }

    /// <summary>Builds the sharing adaptive card payload.</summary>
    private static object BuildSharingCard(string link, string sessionId) => new
    {
        type = "AdaptiveCard",
        version = "1.4",
        body = new[]
        {
            new
            {
                type = "TextBlock",
                wrap = true,
                text =
                    "Open the secure support companion. Sharing stays local until you request analysis in this Teams chat. I can guide you, but cannot control your device.",
            },
        },
        actions = new object[]
        {
            new
            {
                type = "Action.OpenUrl",
                title = "Open support companion",
                url = link,
            },
            new
            {
                type = "Action.Submit",
                title = "Analyze shared screen",
                data = new { action = "analyze", sessionId },
            },
        },
    };

    /// <summary>Claims, completes and marks as sent the broker command for a start/share request.</summary>
    private async Task CompleteShareCommandAsync(
        string sessionId, string commandId, CancellationToken cancellationToken)
    {
        var path = CommandPath(sessionId, commandId);
        await _broker.PostAsync($"{path}/claim", new { }, cancellationToken);
        await _broker.PostAsync($"{path}/complete",
            new { text = "Open the support companion to share your screen." },
            cancellationToken);
        await _broker.PostAsync($"{path}/delivery",
            new { status = "sent" }, cancellationToken);
    }

    /// <summary>
    /// Executes the command, streaming progress where the channel supports it, then
    /// delivers the result only if the delivery fence still allows it.
    /// </summary>
    private async Task ProcessAsync(
        string sessionId,
        string commandId,
        ITurnContext turnContext,
        CancellationToken cancellationToken)
    {
        var reply = new StreamingReply(turnContext, commandId, _logger);
        var completed = await ExecuteAsync(
            sessionId, commandId, reply.EmitProgressAsync, cancellationToken);
        if (completed is null)
        {
            await reply.ResetIfStartedAsync();
            return;
        }
        var (result, expectedStatus) = completed.Value;
        await DeliverAsync(sessionId, commandId, reply, result, expectedStatus, cancellationToken);
    }

    /// <summary>
    /// Re-reads the command, sends the result if delivery is still allowed and records the
    /// delivery outcome; any failure is recorded as an uncertain delivery.
    /// </summary>
    private async Task DeliverAsync(
        string sessionId,
        string commandId,
        StreamingReply reply,
        string result,
        string expectedStatus,
        CancellationToken cancellationToken)
    {
        try
        {
            var current = await _broker.GetAsync(CommandPath(sessionId, commandId), cancellationToken);
            if (!DeliveryAllowed(current, expectedStatus))
            {
                await reply.ResetIfStartedAsync();
                return;
            }
            await reply.SendFinalAsync(result, cancellationToken);
            await MarkDeliveryAsync(
                sessionId, commandId, "sent", cancellationToken);
        }
        catch (Exception error)
        {
            _logger.LogError(
                "delivery_failed command={Command} kind={Kind}",
                commandId, error.GetType().Name);
            await MarkDeliveryAsync(
                sessionId, commandId, "uncertain", CancellationToken.None);
        }
    }

    /// <summary>
    /// Claims the command and runs the orchestrator. Returns the reply text with the
    /// command status it should be delivered under, or null when the command was claimed
    /// elsewhere or no longer exists.
    /// </summary>
    private async Task<(string Result, string ExpectedStatus)?> ExecuteAsync(
        string sessionId,
        string commandId,
        Func<string, CancellationToken, Task> onProgress,
        CancellationToken cancellationToken)
    {
        if (await TryClaimCommandAsync(sessionId, commandId, cancellationToken) is not { } command)
        {
            return null;
        }
        _conversations.Begin(sessionId, PreviousSpecialistResponseId(command));
        try
        {
            var result = await AnswerAndCompleteAsync(
                sessionId, commandId, command, onProgress, cancellationToken);
            return (result, "done");
        }
        catch (Exception error) when (IsAnalysisFailure(error))
        {
            return await FailCommandAsync(sessionId, commandId, error);
        }
    }

    /// <summary>Claims the command for this agent; returns null if another worker already claimed it.</summary>
    private async Task<JsonElement?> TryClaimCommandAsync(
        string sessionId, string commandId, CancellationToken cancellationToken)
    {
        try
        {
            return await _broker.PostAsync(
                $"{CommandPath(sessionId, commandId)}/claim", new { }, cancellationToken);
        }
        catch (BrokerException error)
            when (error.StatusCode == HttpStatusCode.Conflict)
        {
            return null;
        }
    }

    private static string? PreviousSpecialistResponseId(JsonElement command) =>
        command.TryGetProperty("specialistResponseId", out var previous) &&
        previous.ValueKind == JsonValueKind.String ? previous.GetString() : null;

    /// <summary>
    /// Answers the claimed command within a 120 second budget and records the answer and
    /// the specialist's new response ID on the broker.
    /// </summary>
    private async Task<string> AnswerAndCompleteAsync(
        string sessionId,
        string commandId,
        JsonElement command,
        Func<string, CancellationToken, Task> onProgress,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        var result = await _orchestrator.AnswerAsync(
            sessionId,
            commandId,
            command.GetProperty("text").GetString()!,
            command.GetProperty("history"),
            command.GetProperty("analyze").GetBoolean(),
            onProgress,
            timeout.Token);
        await _broker.PostAsync(
            $"{CommandPath(sessionId, commandId)}/complete",
            new { text = result, specialistResponseId = _conversations.End(sessionId) },
            timeout.Token);
        return result;
    }

    private static bool IsAnalysisFailure(Exception error) =>
        error is BrokerException or ModelException or HttpRequestException or
            OperationCanceledException or InvalidDataException;

    /// <summary>
    /// Records an analysis failure on the broker with a user-safe message. Returns that
    /// message for delivery, or null when the command is gone or was superseded.
    /// </summary>
    private async Task<(string Result, string ExpectedStatus)?> FailCommandAsync(
        string sessionId, string commandId, Exception error)
    {
        _conversations.End(sessionId);
        LogAnalysisFailure(commandId, error);
        var failureMessage = FailureMessageFor(error);
        var status = await _broker.TryPostAsync(
            $"{CommandPath(sessionId, commandId)}/fail",
            new { message = failureMessage },
            CancellationToken.None);
        if (status is HttpStatusCode.NotFound or HttpStatusCode.Conflict or
            HttpStatusCode.Gone)
        {
            return null;
        }
        if ((int)status >= 400)
        {
            throw new BrokerException(status);
        }
        return (failureMessage, "failed");
    }

    /// <summary>Logs an analysis failure, adding sanitized model diagnostics when available.</summary>
    private void LogAnalysisFailure(string commandId, Exception error)
    {
        if (error is ModelException modelError)
        {
            _logger.LogError(
                "analysis_failed command={Command} kind={Kind} status={Status} code={Code} request_id={RequestId}",
                commandId,
                error.GetType().Name,
                modelError.StatusCode,
                DiagnosticIdentifier(modelError.ErrorCode),
                DiagnosticIdentifier(modelError.RequestId));
            return;
        }
        _logger.LogError(
            "analysis_failed command={Command} kind={Kind}",
            commandId, error.GetType().Name);
    }

    private static string FailureMessageFor(Exception error) => error switch
    {
        BrokerException { StatusCode: HttpStatusCode.RequestTimeout } => CaptureTimeoutMessage,
        ModelException { IsContentFiltered: true } => ContentBlockedMessage,
        _ => AnalysisFailureMessage,
    };

    /// <summary>
    /// Records the delivery outcome for a command. Missing, conflicting or expired
    /// commands are ignored; other broker errors are thrown.
    /// </summary>
    private async Task MarkDeliveryAsync(
        string sessionId,
        string commandId,
        string status,
        CancellationToken cancellationToken)
    {
        var response = await _broker.TryPostAsync(
            $"{CommandPath(sessionId, commandId)}/delivery",
            new { status },
            cancellationToken);
        if (response is not (
                HttpStatusCode.NotFound or HttpStatusCode.Conflict or
                HttpStatusCode.Gone) &&
            (int)response >= 400)
        {
            throw new BrokerException(response);
        }
    }

    private static string CommandPath(string sessionId, string commandId) =>
        $"/internal/sessions/{sessionId}/commands/{commandId}";

    /// <summary>
    /// Records an activity ID for de-duplication, pruning expired entries once the cache
    /// grows past 256 items. Returns false if the ID was already recorded.
    /// </summary>
    private bool TryRecordActivity(string activityId)
    {
        var now = DateTimeOffset.UtcNow;
        if (_seenActivities.Count > 256)
        {
            foreach (var entry in _seenActivities)
            {
                if (now - entry.Value > ActivityDeduplicationWindow)
                {
                    _seenActivities.TryRemove(entry.Key, out _);
                }
            }
        }
        return _seenActivities.TryAdd(activityId, now);
    }

    /// <summary>Logs an unhandled turn error and sends the user a generic retry message.</summary>
    private async Task OnErrorAsync(
        ITurnContext turnContext,
        ITurnState turnState,
        Exception error,
        CancellationToken cancellationToken)
    {
        _logger.LogError(
            "activity_failed kind={Kind}", error.GetType().Name);
        var message = error is BrokerException { StatusCode: HttpStatusCode.Conflict }
            ? "Another request is already in progress for this session. Please wait a moment and try again."
            : "The support service could not complete that request. Please retry.";
        await turnContext.SendActivityAsync(
            message,
            cancellationToken: cancellationToken);
    }

    /// <summary>Returns the value if it is a safe diagnostic identifier, otherwise "unavailable".</summary>
    public static string DiagnosticIdentifier(string? value) =>
        value is not null && DiagnosticPattern().IsMatch(value)
            ? value
            : "unavailable";

    private static string? Action(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty("action", out var action)
            ? action.GetString()
            : null;

    private static string? StringProperty(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition =
                System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };

    [GeneratedRegex(@"^[A-Za-z0-9_.:-]{1,128}$")]
    private static partial Regex DiagnosticPattern();

    /// <summary>The validated Entra user and, for analyze card submits, the broker session the card is bound to.</summary>
    private readonly record struct ValidatedSender(string UserId, JsonElement? BoundSession);

    /// <summary>
    /// Sends progress as Teams streaming updates when the channel supports streaming and
    /// the caller did not request expectReplies, then sends the final reply either as the
    /// end of that stream or as a normal message.
    /// </summary>
    private sealed class StreamingReply(
        ITurnContext turnContext, string commandId, ILogger logger)
    {
        private readonly bool _streamingEnabled =
            !string.Equals(turnContext.Activity.DeliveryMode, "expectReplies", StringComparison.OrdinalIgnoreCase) &&
            turnContext.StreamingResponse.IsStreamingChannel;
        private bool _streamingStarted;

        /// <summary>Queues an informative update; failures are logged and never fail the turn.</summary>
        public async Task EmitProgressAsync(string status, CancellationToken cancellationToken)
        {
            if (!_streamingEnabled)
            {
                return;
            }
            try
            {
                await turnContext.StreamingResponse.QueueInformativeUpdateAsync(status, cancellationToken);
                _streamingStarted = true;
            }
            catch (Exception error)
            {
                logger.LogDebug(
                    "progress_update_skipped command={Command} kind={Kind}",
                    commandId, error.GetType().Name);
            }
        }

        /// <summary>Discards any started stream so no partial reply remains visible.</summary>
        public async Task ResetIfStartedAsync()
        {
            if (_streamingStarted)
            {
                await turnContext.StreamingResponse.ResetAsync(CancellationToken.None);
            }
        }

        /// <summary>Sends the final reply, completing the stream if one was started.</summary>
        public async Task SendFinalAsync(string result, CancellationToken cancellationToken)
        {
            if (_streamingStarted)
            {
                turnContext.StreamingResponse.QueueTextChunk(result);
                await turnContext.StreamingResponse.EndStreamAsync(cancellationToken);
                return;
            }
            await turnContext.SendActivityAsync(
                result, cancellationToken: cancellationToken);
        }
    }
}
