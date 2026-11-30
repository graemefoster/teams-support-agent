using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Builder.State;
using Microsoft.Agents.Connector;
using Microsoft.Agents.Core.Models;

namespace TeamsSupport.Agent;

public sealed partial class ScreenSupportAgent : AgentApplication
{
    private const string GraphScreenshotText =
        "Shared from the support companion.";
    private const string AnalysisFailureMessage =
        "I couldn't complete that request because the support service encountered an error. Please try again.";
    private const string CaptureTimeoutMessage =
        "The screenshot timed out. Make sure the support companion window is open and sharing, then try again.";
    private const string ContentBlockedMessage =
        "I couldn't analyse that page because Azure's content safety filter blocked it. Try a different page, or describe the problem in text.";
    private readonly AgentSettings _settings;
    private readonly BrokerClient _broker;
    private readonly SupportModel _model;
    private readonly ILogger<ScreenSupportAgent> _logger;

    public ScreenSupportAgent(
        AgentApplicationOptions options,
        AgentSettings settings,
        BrokerClient broker,
        SupportModel model,
        ILogger<ScreenSupportAgent> logger) : base(options)
    {
        _settings = settings;
        _broker = broker;
        _model = model;
        _logger = logger;
        OnActivity(ActivityTypes.Message, OnMessageAsync);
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

    private async Task OnMessageAsync(
        ITurnContext turnContext,
        ITurnState turnState,
        CancellationToken cancellationToken)
    {
        var activity = turnContext.Activity;
        var value = JsonSerializer.SerializeToElement(
            activity.Value ?? new { }, JsonOptions);
        JsonElement? boundSession = null;
        string userId;
        try
        {
            ChannelValidation.ValidateIdentity(
                activity, _settings.TenantId, _settings.Playground?.ServiceUrl);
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
                activity, _settings.TenantId, boundSession,
                _settings.Playground?.ServiceUrl);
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

        (byte[] Bytes, string ContentType)? attachedImage;
        try
        {
            attachedImage = await InboundImageAsync(
                turnContext, activity, cancellationToken);
            attachedImage ??= await PostedGraphImageAsync(
                activity, cancellationToken);
        }
        catch (Exception error) when (
            error is InvalidDataException or IOException or HttpRequestException or BrokerException)
        {
            _logger.LogWarning(
                "attachment_rejected kind={Kind}", error.GetType().Name);
            await turnContext.SendActivityAsync(
                "I couldn't read that image securely. Attach a PNG or JPEG under 4 MB and try again.",
                cancellationToken: cancellationToken);
            return;
        }

        var text = (activity.Text ?? "").Trim();
        if (Action(value) == "analyze")
        {
            text =
                "/analyze Please inspect the current screen and help with the visible issue.";
        }
        if (string.IsNullOrEmpty(text) && attachedImage is not null)
        {
            text = "Please analyze the attached screenshot.";
        }
        else if (string.IsNullOrEmpty(text))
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
            session, command, turnContext, attachedImage, cancellationToken);
    }

    private async Task ProcessAsync(
        string sessionId,
        string commandId,
        ITurnContext turnContext,
        (byte[] Bytes, string ContentType)? providedImage,
        CancellationToken cancellationToken)
    {
        var completed = await ExecuteAsync(
            sessionId, commandId, providedImage, cancellationToken);
        if (completed is null)
        {
            return;
        }
        var (result, expectedStatus) = completed.Value;
        var path = $"/internal/sessions/{sessionId}/commands/{commandId}";
        try
        {
            var current = await _broker.GetAsync(path, cancellationToken);
            if (!DeliveryAllowed(current, expectedStatus))
            {
                return;
            }
            await turnContext.SendActivityAsync(
                result, cancellationToken: cancellationToken);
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
        (byte[] Bytes, string ContentType)? providedImage,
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
            var image = providedImage;
            string? pageText = null;
            (byte[] Bytes, string ContentType)? overview = null;
            if (command.GetProperty("analyze").GetBoolean() && image is null)
            {
                var captured = await _broker.CaptureAsync(
                    $"/internal/sessions/{sessionId}/capture",
                    new { commandId },
                    timeout.Token);
                image = (captured.Bytes, captured.ContentType);
                pageText = captured.PageText;
                if (captured.Overview is not null)
                {
                    overview = (captured.Overview, captured.ContentType);
                }
            }
            var result = await _model.AnswerAsync(
                command.GetProperty("text").GetString()!,
                command.GetProperty("history"),
                image,
                timeout.Token,
                pageText,
                overview);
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

    private async Task<(byte[] Bytes, string ContentType)?> InboundImageAsync(
        ITurnContext turnContext,
        IActivity activity,
        CancellationToken cancellationToken)
    {
        foreach (var attachment in activity.Attachments ?? [])
        {
            var type = attachment.ContentType;
            if (type is not ("image/jpeg" or "image/png") ||
                string.IsNullOrEmpty(attachment.ContentUrl))
            {
                continue;
            }
            byte[] bytes;
            var prefix = $"data:{type};base64,";
            if (attachment.ContentUrl.StartsWith(
                    prefix, StringComparison.Ordinal))
            {
                try
                {
                    bytes = Convert.FromBase64String(
                        attachment.ContentUrl[prefix.Length..]);
                }
                catch (FormatException error)
                {
                    throw new InvalidDataException(
                        "The attached image is not valid base64.", error);
                }
            }
            else
            {
                var source = new Uri(activity.ServiceUrl);
                var target = new Uri(attachment.ContentUrl);
                var match = AttachmentPath().Match(target.AbsolutePath);
                if (target.Scheme != Uri.UriSchemeHttps ||
                    target.Host != source.Host || !match.Success)
                {
                    throw new InvalidDataException(
                        "The attached image URL is not a trusted Teams attachment.");
                }
                var connector = turnContext.Services.Get<IConnectorClient>() ??
                    throw new InvalidDataException(
                        "The Teams attachment client is unavailable.");
                await using var stream =
                    await connector.Attachments.GetAttachmentAsync(
                        Uri.UnescapeDataString(match.Groups[1].Value),
                        Uri.UnescapeDataString(match.Groups[2].Value),
                        cancellationToken);
                using var memory = new MemoryStream();
                await stream.CopyToAsync(memory, cancellationToken);
                bytes = memory.ToArray();
            }
            if (bytes.Length is 0 or > 4 * 1024 * 1024)
            {
                throw new InvalidDataException(
                    "The attached image is empty or too large.");
            }
            SupportModel.ImageDataUrl(bytes, type);
            return (bytes, type);
        }
        return null;
    }

    private async Task<(byte[] Bytes, string ContentType)?> PostedGraphImageAsync(
        IActivity activity, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(activity.Id) ||
            !(activity.Text ?? "").Contains(
                GraphScreenshotText, StringComparison.Ordinal))
        {
            return null;
        }
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                return await _broker.PostBytesAsync(
                    $"/internal/messages/{Uri.EscapeDataString(activity.Id)}/frame",
                    new { },
                    cancellationToken);
            }
            catch (BrokerException error)
                when (error.StatusCode == HttpStatusCode.NotFound)
            {
                if (attempt == 9)
                {
                    return null;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            }
        }
        return null;
    }

    private async Task OnErrorAsync(
        ITurnContext turnContext,
        ITurnState turnState,
        Exception error,
        CancellationToken cancellationToken)
    {
        _logger.LogError(
            "activity_failed kind={Kind}", error.GetType().Name);
        await turnContext.SendActivityAsync(
            "The support service could not complete that request. Please retry.",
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

    [GeneratedRegex(@"(?:^|/)v3/attachments/([^/]+)/views/([^/]+)$")]
    private static partial Regex AttachmentPath();

    [GeneratedRegex(@"^[A-Za-z0-9_.:-]{1,128}$")]
    private static partial Regex DiagnosticPattern();
}
