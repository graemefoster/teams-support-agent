using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace TeamsSupport.Web;

public sealed record GraphConfiguration(
    string TenantId,
    string ClientId,
    string ClientSecret,
    string TeamsAppId);

public interface IGraphClient
{
    Task<string> ResolveChatAsync(string userAssertion, string userId,
        CancellationToken cancellationToken = default);
    Task<string> PostScreenshotAsync(string userAssertion, string chatId, Frame screenshot,
        CancellationToken cancellationToken = default);
}

public sealed class GraphClient(
    GraphConfiguration configuration,
    HttpClient client) : IGraphClient
{
    public async Task<string> ResolveChatAsync(
        string userAssertion, string userId, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(userId, out _))
        {
            throw ApiException.Invalid("A valid signed-in user ID is required.");
        }

        var accessToken = await AccessTokenAsync(userAssertion, cancellationToken);
        var baseUrl =
            $"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(userId)}/teamwork/installedApps";
        var filter = Uri.EscapeDataString($"teamsApp/externalId eq '{configuration.TeamsAppId}'");
        using var installed = await SendAsync(
            HttpMethod.Get, $"{baseUrl}?$expand=teamsApp&$filter={filter}", accessToken, null,
            cancellationToken);
        if (!installed.IsSuccessStatusCode)
        {
            throw new ApiException(502, "graph_chat_lookup_failed",
                "Cannot find the support app's Teams chat. Check consent for TeamsAppInstallation.ReadForUser, then sign in again.");
        }

        using var installedJson = await JsonDocument.ParseAsync(
            await installed.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        var root = installedJson.RootElement;
        if (!root.TryGetProperty("value", out var values) ||
            values.ValueKind != JsonValueKind.Array || values.GetArrayLength() != 1 ||
            root.TryGetProperty("@odata.nextLink", out _))
        {
            throw new ApiException(502, "graph_app_not_found",
                "Could not identify exactly one installed support app. Check that this Teams app is installed for your account.");
        }

        var installation = values[0];
        var installationId = installation.GetProperty("id").GetString();
        var externalId = installation.GetProperty("teamsApp").GetProperty("externalId").GetString();
        if (string.IsNullOrEmpty(installationId) || installationId.Length > 1024 ||
            externalId != configuration.TeamsAppId)
        {
            throw new ApiException(502, "graph_response_invalid",
                "Microsoft Graph returned an invalid support app installation.");
        }

        using var response = await SendAsync(HttpMethod.Get,
            $"{baseUrl}/{Uri.EscapeDataString(installationId)}/chat?$select=id",
            accessToken, null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new ApiException(502, "graph_chat_lookup_failed",
                "Microsoft Graph could not retrieve this support app's personal chat.");
        }
        using var chatJson = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        var chatId = chatJson.RootElement.GetProperty("id").GetString();
        if (!ValidOpaqueId(chatId, 512))
        {
            throw new ApiException(502, "graph_response_invalid",
                "Microsoft Graph returned an invalid chat ID.");
        }
        return chatId!;
    }

    public async Task<string> PostScreenshotAsync(
        string userAssertion, string chatId, Frame screenshot,
        CancellationToken cancellationToken = default)
    {
        if (!ValidOpaqueId(chatId, 512))
        {
            throw ApiException.Invalid("chatId must identify the current Teams chat.");
        }

        var accessToken = await AccessTokenAsync(userAssertion, cancellationToken);
        var content = JsonSerializer.Serialize(new
        {
            body = new
            {
                contentType = "html",
                content = "<p>Shared from the support companion.</p><img src=\"../hostedContents/1/$value\" alt=\"Shared screenshot\">",
            },
            hostedContents = new[]
            {
                new Dictionary<string, object>
                {
                    ["@microsoft.graph.temporaryId"] = "1",
                    ["contentBytes"] = Convert.ToBase64String(screenshot.Bytes),
                    ["contentType"] = screenshot.Type,
                },
            },
        }, JsonDefaults.Options);
        using var response = await SendAsync(HttpMethod.Post,
            $"https://graph.microsoft.com/v1.0/chats/{Uri.EscapeDataString(chatId)}/messages",
            accessToken, content, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new ApiException(502, "graph_post_failed",
                "Microsoft Graph did not accept the screenshot message.");
        }
        using var responseJson = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        var messageId = responseJson.RootElement.GetProperty("id").GetString();
        if (!ValidOpaqueId(messageId, 256))
        {
            throw new ApiException(502, "graph_response_invalid",
                "Microsoft Graph returned an invalid message response.");
        }
        return messageId!;
    }

    private async Task<string> AccessTokenAsync(
        string assertion, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://login.microsoftonline.com/{configuration.TenantId}/oauth2/v2.0/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = configuration.ClientId,
                ["client_secret"] = configuration.ClientSecret,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = assertion,
                ["requested_token_use"] = "on_behalf_of",
                ["scope"] = "https://graph.microsoft.com/.default",
            }),
        };
        using var response = await SendCoreAsync(request, cancellationToken);
        using var payload = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        if (!response.IsSuccessStatusCode ||
            !payload.RootElement.TryGetProperty("access_token", out var token) ||
            string.IsNullOrEmpty(token.GetString()))
        {
            throw new ApiException(502, "graph_token_failed",
                "Microsoft Graph authorization failed.");
        }
        return token.GetString()!;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string url, string accessToken, string? content,
        CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (content is not null)
        {
            request.Content = new StringContent(content, Encoding.UTF8, "application/json");
        }
        return await SendCoreAsync(request, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendCoreAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            return await client.SendAsync(request, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ApiException(502, "graph_unavailable",
                "Microsoft Graph did not respond. Check Teams before retrying; a submitted message might still have been delivered.");
        }
        catch (HttpRequestException)
        {
            throw new ApiException(502, "graph_unavailable",
                "Microsoft Graph did not respond. Check Teams before retrying; a submitted message might still have been delivered.");
        }
    }

    private static bool ValidOpaqueId(string? value, int maximum) =>
        !string.IsNullOrEmpty(value) && value.Length <= maximum &&
        value.All(character => !char.IsControl(character));
}
