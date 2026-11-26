using System.Net;
using System.Text.Json;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Core.Models;
using IMiddleware = Microsoft.Agents.Builder.IMiddleware;

namespace TeamsSupport.Agent;

public sealed class TeamsSsoValidationMiddleware(
    AgentSettings settings, BrokerClient broker,
    ILogger<TeamsSsoValidationMiddleware> logger) : IMiddleware
{
    public async Task OnTurnAsync(
        ITurnContext context, NextDelegate next, CancellationToken cancellationToken)
    {
        var activity = context.Activity;
        if (settings.Local)
        {
            logger.LogInformation(
                "local_activity type={Type} name={Name} channel={Channel} conversation_type={ConversationType} sender_aad_present={SenderPresent}",
                activity.Type, activity.Name, activity.ChannelId,
                activity.Conversation?.ConversationType,
                !string.IsNullOrEmpty(activity.From?.AadObjectId));
        }
        if (activity.Type != ActivityTypes.Message &&
            activity.Name is not ("signin/tokenExchange" or "signin/verifyState" or "tokens/response"))
        {
            await next(cancellationToken);
            return;
        }

        try
        {
            ChannelValidation.ValidateIdentity(activity, settings.TenantId);
            JsonElement? boundSession = null;
            var value = JsonSerializer.SerializeToElement(activity.Value ?? new { });
            if (activity.Type == ActivityTypes.Message &&
                value.ValueKind == JsonValueKind.Object &&
                value.TryGetProperty("action", out var action) &&
                action.GetString() == "analyze")
            {
                if (!value.TryGetProperty("sessionId", out var sessionId) ||
                    !Guid.TryParse(sessionId.GetString(), out _))
                {
                    throw new InvalidDataException("Analyze callback has no session binding.");
                }
                boundSession = await broker.GetAsync(
                    $"/internal/sessions/{sessionId.GetString()}", cancellationToken);
            }
            ChannelValidation.Validate(activity, settings.TenantId, boundSession);
        }
        catch (Exception error) when (error is InvalidDataException ||
            error is BrokerException { StatusCode: HttpStatusCode.NotFound })
        {
            logger.LogWarning("sso_context_rejected kind={Kind}", error.GetType().Name);
            if (activity.Type == ActivityTypes.Invoke)
            {
                await context.SendActivityAsync(new Activity
                {
                    Type = ActivityTypes.InvokeResponse,
                    Value = new InvokeResponse { Status = 403 },
                }, cancellationToken);
            }
            else
            {
                await context.SendActivityAsync(
                    "This app supports signed-in users in this tenant's personal Teams chats. Send /share for a fresh sharing card.",
                    cancellationToken: cancellationToken);
            }
            return;
        }
        await next(cancellationToken);
    }
}
