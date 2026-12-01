using System.Net;
using System.Text.Json;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Core.Models;
using IMiddleware = Microsoft.Agents.Builder.IMiddleware;

namespace TeamsSupport.Agent;

/// <summary>
/// Agent pipeline middleware that rejects message Activities outside this tenant's
/// signed-in personal Teams chats (or analyze callbacks not matching their bound
/// session) before they reach the agent.
/// </summary>
public sealed class TeamsMessageValidationMiddleware(
    AgentSettings settings, BrokerClient broker,
    ILogger<TeamsMessageValidationMiddleware> logger) : IMiddleware
{
    /// <summary>Validates message Activities and replies with guidance instead of continuing when validation fails.</summary>
    public async Task OnTurnAsync(
        ITurnContext context, NextDelegate next, CancellationToken cancellationToken)
    {
        var activity = context.Activity;
        if (settings.Local)
        {
            LogLocalActivity(activity);
        }
        if (activity.Type == ActivityTypes.Message &&
            !await TryValidateMessageAsync(context, cancellationToken))
        {
            return;
        }
        await next(cancellationToken);
    }

    private void LogLocalActivity(IActivity activity) =>
        logger.LogInformation(
            "local_activity type={Type} name={Name} channel={Channel} conversation_type={ConversationType} sender_aad_present={SenderPresent}",
            activity.Type, activity.Name, activity.ChannelId,
            activity.Conversation?.ConversationType,
            !string.IsNullOrEmpty(activity.From?.AadObjectId));

    /// <summary>
    /// Validates identity, tenant and conversation (and the bound session for analyze
    /// callbacks). On failure logs, replies to the user and returns false.
    /// </summary>
    private async Task<bool> TryValidateMessageAsync(
        ITurnContext context, CancellationToken cancellationToken)
    {
        var activity = context.Activity;
        try
        {
            ChannelValidation.ValidateIdentity(activity, settings.TenantId);
            var boundSession = await LoadAnalyzeSessionAsync(activity, cancellationToken);
            ChannelValidation.Validate(activity, settings.TenantId, boundSession);
            return true;
        }
        catch (Exception error) when (error is InvalidDataException ||
            error is BrokerException { StatusCode: HttpStatusCode.NotFound })
        {
            logger.LogWarning("teams_context_rejected kind={Kind}", error.GetType().Name);
            await context.SendActivityAsync(
                "This app supports signed-in users in this tenant's personal Teams chats. Send /share for a fresh sharing card.",
                cancellationToken: cancellationToken);
            return false;
        }
    }

    /// <summary>
    /// For analyze card callbacks, loads the broker session named in the card; returns null
    /// for other messages. Throws when the callback has no valid session ID.
    /// </summary>
    private async Task<JsonElement?> LoadAnalyzeSessionAsync(
        IActivity activity, CancellationToken cancellationToken)
    {
        var value = JsonSerializer.SerializeToElement(activity.Value ?? new { });
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("action", out var action) ||
            action.GetString() != "analyze")
        {
            return null;
        }
        if (!value.TryGetProperty("sessionId", out var sessionId) ||
            !Guid.TryParse(sessionId.GetString(), out _))
        {
            throw new InvalidDataException("Analyze callback has no session binding.");
        }
        return await broker.GetAsync(
            $"/internal/sessions/{sessionId.GetString()}", cancellationToken);
    }
}
