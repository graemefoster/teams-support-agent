using System.Text.Json;
using Microsoft.Agents.Core.Models;

namespace TeamsSupport.Agent;

/// <summary>
/// Validates that an Activity comes from a signed-in user in the configured tenant over
/// a trusted Teams connector, and that analyze callbacks match their bound session.
/// Failures throw <see cref="InvalidDataException"/>.
/// </summary>
public static class ChannelValidation
{
    /// <summary>
    /// Checks channel, tenant, signed-in user and connector endpoint, and returns the
    /// user's Entra object ID.
    /// </summary>
    public static string ValidateIdentity(IActivity activity, string tenantId)
    {
        if (activity.ChannelId != Channels.Msteams ||
            activity.Conversation is null)
        {
            throw new InvalidDataException(
                "Only personal Teams conversations are supported.");
        }
        if (ResolveTenantId(activity) != tenantId)
        {
            throw new InvalidDataException("Tenant does not match.");
        }
        var userId = activity.From?.AadObjectId;
        if (string.IsNullOrEmpty(userId))
        {
            throw new InvalidDataException(
                "A signed-in Teams user is required.");
        }
        if (!IsTrustedConnector(activity.ServiceUrl))
        {
            throw new InvalidDataException(
                "Unsupported Teams connector endpoint.");
        }
        return userId;
    }

    /// <summary>
    /// Validates identity and conversation scope. Without a bound session only personal
    /// chats are allowed; with one, the analyze callback must match the session's tenant,
    /// user and saved personal conversation. Returns the user's Entra object ID.
    /// </summary>
    public static string Validate(
        IActivity activity, string tenantId, JsonElement? boundSession = null)
    {
        var userId = ValidateIdentity(activity, tenantId);
        if (boundSession is null)
        {
            if (activity.Conversation?.ConversationType != "personal")
            {
                throw new InvalidDataException(
                    "Only personal Teams conversations are supported.");
            }
            return userId;
        }
        if (!MatchesBoundSession(activity, tenantId, userId, boundSession.Value))
        {
            throw new InvalidDataException(
                "Analyze callback does not match its bound personal Teams conversation.");
        }
        return userId;
    }

    /// <summary>Reads the tenant from Teams channel data, falling back to the conversation's tenant.</summary>
    private static string? ResolveTenantId(IActivity activity)
    {
        var channelData = JsonSerializer.SerializeToElement(
            activity.ChannelData ?? new { });
        return channelData.TryGetProperty("tenant", out var tenant) &&
            tenant.TryGetProperty("id", out var tenantValue)
                ? tenantValue.GetString()
                : activity.Conversation!.TenantId;
    }

    /// <summary>Accepts only HTTPS Teams connector hosts (smba.trafficmanager.net or *.botframework.com).</summary>
    private static bool IsTrustedConnector(string? serviceUrl) =>
        Uri.TryCreate(serviceUrl, UriKind.Absolute, out var service) &&
        service.Scheme == Uri.UriSchemeHttps &&
        (service.Host == "smba.trafficmanager.net" ||
         service.Host.EndsWith(".botframework.com",
             StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Checks an analyze callback (sent from a personal or group chat) against the session
    /// it names: same session ID, tenant and user, and the session's saved personal Teams
    /// conversation is the one the callback arrived in.
    /// </summary>
    private static bool MatchesBoundSession(
        IActivity activity, string tenantId, string userId, JsonElement session)
    {
        var value = JsonSerializer.SerializeToElement(activity.Value ?? new { });
        var reference = session.GetProperty("conversationReference");
        var savedConversation = reference.GetProperty("conversation");
        return activity.Conversation?.ConversationType is "personal" or "groupChat" &&
            value.TryGetProperty("action", out var action) &&
            action.GetString() == "analyze" &&
            value.GetProperty("sessionId").GetString() ==
            session.GetProperty("id").GetString() &&
            session.GetProperty("tenantId").GetString() == tenantId &&
            session.GetProperty("userId").GetString() == userId &&
            reference.GetProperty("channelId").GetString() == "msteams" &&
            savedConversation.GetProperty("conversationType").GetString() == "personal" &&
            !string.IsNullOrEmpty(activity.Conversation.Id) &&
            savedConversation.GetProperty("id").GetString() == activity.Conversation.Id;
    }
}
