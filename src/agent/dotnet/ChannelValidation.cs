using System.Text.Json;
using Microsoft.Agents.Core.Models;

namespace TeamsSupport.Agent;

public static class ChannelValidation
{
    public static string ValidateIdentity(
        IActivity activity, string tenantId, Uri? playgroundServiceUrl = null)
    {
        if (activity.ChannelId != Channels.Msteams ||
            activity.Conversation is null)
        {
            throw new InvalidDataException(
                "Only personal Teams conversations are supported.");
        }
        var channelData = JsonSerializer.SerializeToElement(
            activity.ChannelData ?? new { });
        var actualTenant =
            channelData.TryGetProperty("tenant", out var tenant) &&
            tenant.TryGetProperty("id", out var tenantValue)
                ? tenantValue.GetString()
                : activity.Conversation.TenantId;
        if (actualTenant != tenantId)
        {
            throw new InvalidDataException("Tenant does not match.");
        }
        var userId = activity.From?.AadObjectId;
        if (string.IsNullOrEmpty(userId))
        {
            throw new InvalidDataException(
                "A signed-in Teams user is required.");
        }
        if (!Uri.TryCreate(activity.ServiceUrl, UriKind.Absolute, out var service) ||
            (playgroundServiceUrl is not null
                ? service.AbsoluteUri != playgroundServiceUrl.AbsoluteUri
                : service.Scheme != Uri.UriSchemeHttps ||
                  !(service.Host == "smba.trafficmanager.net" ||
                    service.Host.EndsWith(".botframework.com",
                        StringComparison.OrdinalIgnoreCase))))
        {
            throw new InvalidDataException(
                "Unsupported Teams connector endpoint.");
        }
        return userId;
    }

    public static string Validate(
        IActivity activity, string tenantId, JsonElement? boundSession = null,
        Uri? playgroundServiceUrl = null)
    {
        var userId = ValidateIdentity(
            activity, tenantId, playgroundServiceUrl);
        if (boundSession is null)
        {
            if (activity.Conversation?.ConversationType != "personal")
            {
                throw new InvalidDataException(
                    "Only personal Teams conversations are supported.");
            }
            return userId;
        }

        var value = JsonSerializer.SerializeToElement(activity.Value ?? new { });
        var session = boundSession.Value;
        var reference = session.GetProperty("conversationReference");
        var savedConversation = reference.GetProperty("conversation");
        if (activity.Conversation?.ConversationType is not ("personal" or "groupChat") ||
            !value.TryGetProperty("action", out var action) ||
            action.GetString() != "analyze" ||
            value.GetProperty("sessionId").GetString() !=
            session.GetProperty("id").GetString() ||
            session.GetProperty("tenantId").GetString() != tenantId ||
            session.GetProperty("userId").GetString() != userId ||
            reference.GetProperty("channelId").GetString() != "msteams" ||
            savedConversation.GetProperty("conversationType").GetString() != "personal" ||
            string.IsNullOrEmpty(activity.Conversation.Id) ||
            savedConversation.GetProperty("id").GetString() != activity.Conversation.Id)
        {
            throw new InvalidDataException(
                "Analyze callback does not match its bound personal Teams conversation.");
        }
        return userId;
    }
}
