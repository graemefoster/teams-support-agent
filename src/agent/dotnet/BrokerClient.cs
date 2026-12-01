using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Core;

namespace TeamsSupport.Agent;

/// <summary>
/// Authenticated JSON client for the broker's internal API. Uses an Entra token for
/// HTTPS brokers and the local service token for loopback development brokers.
/// </summary>
public sealed class BrokerClient(
    HttpClient client,
    AgentSettings settings,
    TokenCredential credential)
{
    /// <summary>GETs a broker resource; throws <see cref="BrokerException"/> on a non-success status.</summary>
    public async Task<JsonElement> GetAsync(
        string path, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            HttpMethod.Get, path, null, cancellationToken);
        return await ReadJsonAsync(response, cancellationToken);
    }

    /// <summary>
    /// POSTs a JSON body and returns the JSON response, or a default element for empty
    /// responses; throws <see cref="BrokerException"/> on a non-success status.
    /// </summary>
    public async Task<JsonElement> PostAsync(
        string path, object body, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            HttpMethod.Post, path, body, cancellationToken);
        return response.StatusCode == HttpStatusCode.NoContent ||
            response.Content.Headers.ContentLength is 0
            ? default
            : await ReadJsonAsync(response, cancellationToken);
    }

    /// <summary>POSTs a JSON body and returns the status code without throwing for error statuses.</summary>
    public async Task<HttpStatusCode> TryPostAsync(
        string path, object body, CancellationToken cancellationToken = default)
    {
        using var request = await CreateRequestAsync(
            HttpMethod.Post, path, body, cancellationToken);
        using var response = await client.SendAsync(request, cancellationToken);
        return response.StatusCode;
    }

    /// <summary>Sends a request and returns the undisposed response, throwing <see cref="BrokerException"/> on failure.</summary>
    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken)
    {
        using var request = await CreateRequestAsync(
            method, path, body, cancellationToken);
        var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var status = response.StatusCode;
            response.Dispose();
            throw new BrokerException(status);
        }
        return response;
    }

    /// <summary>Builds a bearer-authenticated request for a broker-relative path with an optional JSON body.</summary>
    private async Task<HttpRequestMessage> CreateRequestAsync(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        var request = new HttpRequestMessage(
            method, new Uri(settings.BrokerUrl, path));
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        return request;
    }

    /// <summary>Uses an Entra token for the broker API over HTTPS; otherwise the local service token when configured.</summary>
    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        var useEntra = settings.BrokerUrl.Scheme == Uri.UriSchemeHttps;
        var token = useEntra ? null : settings.LocalServiceToken;
        return token ?? (await credential.GetTokenAsync(
            new TokenRequestContext(
                [$"{settings.ApiClientId}/.default"]),
            cancellationToken)).Token;
    }

    private static async Task<JsonElement> ReadJsonAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream =
            await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(
            stream, cancellationToken: cancellationToken);
        return document.RootElement.Clone();
    }
}

/// <summary>A broker call failed with the given HTTP status.</summary>
public sealed class BrokerException(HttpStatusCode statusCode) : Exception
{
    public HttpStatusCode StatusCode { get; } = statusCode;
}
