using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Builder.State;
using Microsoft.Agents.Core.Models;

namespace TeamsSupport.Agent;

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
    private readonly AgentSettings _settings;
    private readonly BrokerClient _broker;
    private readonly ISupportOrchestrator _orchestrator;
    private readonly DelegatedGraphClient _graph;
    private readonly ILogger<ScreenSupportAgent> _logger;

    public ScreenSupportAgent(
        AgentApplicationOptions options,
        AgentSettings settings,
        BrokerClient broker,
        ISupportOrchestrator orchestrator,
        DelegatedGraphClient graph,
        ILogger<ScreenSupportAgent> logger) : base(options)
    {
        _settings = settings;
        _broker = broker;
        _orchestrator = orchestrator;
        _graph = graph;
        _logger = logger;
        OnMessage("/me", OnMeAsync, autoSignInHandlers: ["graph"]);
        OnMessage("me", OnMeAsync, autoSignInHandlers: ["graph"]);
        OnMessage("/signout", OnSignOutAsync);
        OnMessage("signout", OnSignOutAsync);
        OnActivity(ActivityTypes.Message, OnMessageAsync);
        UserAuthorization.OnUserSignInFailure(async (
            context, state, handler, response, initiatingActivity, cancellationToken) =>
        {
            _logger.LogWarning("user_signin_failed handler={Handler} cause={Cause}",
                handler, response.Cause);
            await context.SendActivityAsync(
                "Graph sign-in failed. Send /signout, then /me to retry. Your tenant may require administrator consent.",
                cancellationToken: cancellationToken);
        });
        OnTurnError(OnErrorAsync);
    }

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

    public static bool DeliveryAllowed(
        JsonElement command, string expectedStatus = "done") =>
        command.GetProperty("status").GetString() == expectedStatus &&
        command.GetProperty("delivery").GetString() == "pending" &&
        (!command.GetProperty("analyze").GetBoolean() ||
         command.GetProperty("generation").GetInt32() ==
         command.GetProperty("currentGeneration").GetInt32());

    public static Uri CompanionLink(Uri publicUrl, string pairingCode) =>
        new(publicUrl, $"/#pair={Uri.EscapeDataString(pairingCode)}");

    private async Task OnSignOutAsync(
        ITurnContext context, ITurnState state, CancellationToken cancellationToken)
    {
        ChannelValidation.Validate(context.Activity, _settings.TenantId);
        await UserAuthorization.SignOutUserAsync(
            context, state, "graph", cancellationToken: cancellationToken);
        await context.SendActivityAsync(
            "Graph sign-in cleared. Send /me to sign in again.",
            cancellationToken: cancellationToken);
    }

    private async Task OnMeAsync(
        ITurnContext context, ITurnState state, CancellationToken cancellationToken)
    {
        var userId = ChannelValidation.Validate(context.Activity, _settings.TenantId);
        var token = await UserAuthorization.GetTurnTokenAsync(
            context, "graph", cancellationToken: cancellationToken);
        try
        {
            var profile = await _graph.GetProfileAsync(token, userId, cancellationToken);
            await context.SendActivityAsync(
                $"Delegated Graph access confirmed. Signed in as {profile.DisplayName}.",
                cancellationToken: cancellationToken);
        }
        catch (Exception error) when (error is HttpRequestException or InvalidDataException or JsonException)
        {
            _logger.LogWarning("graph_profile_failed kind={Kind}", error.GetType().Name);
            await context.SendActivityAsync(
                "I couldn't read a matching Graph profile. Send /signout, then /me to retry with your Teams account.",
                cancellationToken: cancellationToken);
        }
    }

    private async Task OnMessageAsync(
        ITurnContext turnContext,
        ITurnState turnState,
        CancellationToken cancellationToken)
    {
        var activity = turnContext.Activity;
        if (!string.IsNullOrEmpty(activity.Id) && !TryRecordActivity(activity.Id))
        {
            _logger.LogInformation("duplicate_activity_ignored activity={ActivityId}", activity.Id);
            return;
        }
        var value = JsonSerializer.SerializeToElement(
            activity.Value ?? new { }, JsonOptions);
        JsonElement? boundSession = null;
        string userId;
        try
        {
            ChannelValidation.ValidateIdentity(
                activity, _settings.TenantId);
            if (Action(value) == "analyze")
            {
                var sessionId = StringProperty(value, "sessionId");
                if (!Guid.TryParse(sessionId, out _))
                {
                    _logger.LogWarning(
                        "card_rejected reason=missing_session_binding");
                    await turnContext.SendActivityAsync(
                        "This card is out of date. Send /share to get a fresh sharing card.",
                        cancellationToken: cancellationToken);
                    return;
                }
                try
                {
                    boundSession = await _broker.GetAsync(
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
                    return;
                }
            }
            userId = ChannelValidation.Validate(
                activity, _settings.TenantId, boundSession);
        }
        catch (InvalidDataException error)
        {
            _logger.LogWarning(
                "channel_rejected reason={Reason} channel={Channel} conversation_type={ConversationType} sender_aad_present={SenderPresent} card_analyze={CardAnalyze}",
                error.Message,
                activity.ChannelId.ToString()[..Math.Min(
                    activity.ChannelId.ToString().Length, 32)],
                activity.Conversation?.ConversationType,
                !string.IsNullOrEmpty(activity.From?.AadObjectId),
                Action(value) == "analyze");
            await turnContext.SendActivityAsync(
                "This app supports signed-in users in this tenant's personal Teams chats.",
                cancellationToken: cancellationToken);
            return;
        }

        if ((activity.Attachments ?? []).Any(attachment =>
                attachment.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true ||
                attachment.ContentType == "application/vnd.microsoft.teams.file.download.info"))
        {
            await turnContext.SendActivityAsync(
                "Screenshots are supported only through the secure sharing companion. Send /share, start sharing, then send /analyze in Teams.",
                cancellationToken: cancellationToken);
            return;
        }

        var text = (activity.Text ?? "").Trim();
        if (Action(value) == "analyze")
        {
            text =
                "/analyze Please inspect the current screen and help with the visible issue.";
        }
        if (string.IsNullOrEmpty(text))
        {
            text = "/start";
        }
        if (text.Length > 4000)
        {
            await turnContext.SendActivityAsync(
                "Please keep each support message under 4,000 characters.",
                cancellationToken: cancellationToken);
            return;
        }

        var conversationReference = boundSession?.GetProperty(
            "conversationReference") ??
            JsonSerializer.SerializeToElement(
                activity.GetConversationReference(), JsonOptions);
        JsonElement binding;
        try
        {
            binding = await _broker.PostAsync("/internal/bind", new
            {
                tenantId = _settings.TenantId,
                userId,
                conversationReference,
                activityId = activity.Id,
                text,
                analyze = CaptureRequested(text, value),
                expectedSessionId = boundSession?.GetProperty("id").GetString(),
            }, cancellationToken);
        }
        catch (BrokerException error) when (error.StatusCode == HttpStatusCode.RequestEntityTooLarge)
        {
            await turnContext.SendActivityAsync(
                "The support session is full or the request is too large. " +
                "Select End session in the companion, then send /share to start a new session.",
                cancellationToken: cancellationToken);
            return;
        }
        if (binding.GetProperty("duplicate").GetBoolean())
        {
            return;
        }

        var session = binding.GetProperty("sessionId").GetString()!;
        var command = binding.GetProperty("commandId").GetString()!;
        if (text.Equals("/start", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("/share", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("start", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("share", StringComparison.OrdinalIgnoreCase))
        {
            var pairingCode = binding.GetProperty("pairingCode").GetString();
            var link = CompanionLink(_settings.PublicUrl, pairingCode!).AbsoluteUri;
            var card = new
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
                        data = new { action = "analyze", sessionId = session },
                    },
                },
            };
            await turnContext.SendActivityAsync(new Activity
            {
                Type = ActivityTypes.Message,
                Attachments =
                [
                    new Attachment
                    {
                        ContentType =
                            "application/vnd.microsoft.card.adaptive",
                        Content = card,
                    },
                ],
            }, cancellationToken);

            var path = $"/internal/sessions/{session}/commands/{command}";
            await _broker.PostAsync($"{path}/claim", new { }, cancellationToken);
            await _broker.PostAsync($"{path}/complete",
                new { text = "Open the support companion to share your screen." },
                cancellationToken);
            await _broker.PostAsync($"{path}/delivery",
                new { status = "sent" }, cancellationToken);
            return;
        }

        await ProcessAsync(
            session, command, turnContext, cancellationToken);
    }

    private async Task ProcessAsync(
        string sessionId,
        string commandId,
        ITurnContext turnContext,
        CancellationToken cancellationToken)
    {
        var streamingEnabled =
            !string.Equals(turnContext.Activity.DeliveryMode, "expectReplies", StringComparison.OrdinalIgnoreCase) &&
            turnContext.StreamingResponse.IsStreamingChannel;
        var streamingStarted = false;

        async Task EmitProgressAsync(string status, CancellationToken ct)
        {
            if (!streamingEnabled)
            {
                return;
            }
            try
            {
                await turnContext.StreamingResponse.QueueInformativeUpdateAsync(status, ct);
                streamingStarted = true;
            }
            catch (Exception error)
            {
                _logger.LogDebug(
                    "progress_update_skipped command={Command} kind={Kind}",
                    commandId, error.GetType().Name);
            }
        }

        var completed = await ExecuteAsync(
            sessionId, commandId, EmitProgressAsync, cancellationToken);
        if (completed is null)
        {
            if (streamingStarted)
            {
                await turnContext.StreamingResponse.ResetAsync(CancellationToken.None);
            }
            return;
        }
        var (result, expectedStatus) = completed.Value;
        var path = $"/internal/sessions/{sessionId}/commands/{commandId}";
        try
        {
            var current = await _broker.GetAsync(path, cancellationToken);
            if (!DeliveryAllowed(current, expectedStatus))
            {
                if (streamingStarted)
                {
                    await turnContext.StreamingResponse.ResetAsync(CancellationToken.None);
                }
                return;
            }
            if (streamingStarted)
            {
                turnContext.StreamingResponse.QueueTextChunk(result);
                await turnContext.StreamingResponse.EndStreamAsync(cancellationToken);
            }
            else
            {
                await turnContext.SendActivityAsync(
                    result, cancellationToken: cancellationToken);
            }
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

    private async Task<(string Result, string ExpectedStatus)?> ExecuteAsync(
        string sessionId,
        string commandId,
        Func<string, CancellationToken, Task> onProgress,
        CancellationToken cancellationToken)
    {
        var path = $"/internal/sessions/{sessionId}/commands/{commandId}";
        JsonElement command;
        try
        {
            command = await _broker.PostAsync(
                $"{path}/claim", new { }, cancellationToken);
        }
        catch (BrokerException error)
            when (error.StatusCode == HttpStatusCode.Conflict)
        {
            return null;
        }

        try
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
                $"{path}/complete", new { text = result }, timeout.Token);
            return (result, "done");
        }
        catch (Exception error) when (
            error is BrokerException or ModelException or HttpRequestException or
                OperationCanceledException or InvalidDataException)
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
            }
            else
            {
                _logger.LogError(
                    "analysis_failed command={Command} kind={Kind}",
                    commandId, error.GetType().Name);
            }
            var failureMessage = error switch
            {
                BrokerException { StatusCode: HttpStatusCode.RequestTimeout } => CaptureTimeoutMessage,
                ModelException { IsContentFiltered: true } => ContentBlockedMessage,
                _ => AnalysisFailureMessage,
            };
            var status = await _broker.TryPostAsync(
                $"{path}/fail",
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
    }

    private async Task MarkDeliveryAsync(
        string sessionId,
        string commandId,
        string status,
        CancellationToken cancellationToken)
    {
        var response = await _broker.TryPostAsync(
            $"/internal/sessions/{sessionId}/commands/{commandId}/delivery",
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
}
