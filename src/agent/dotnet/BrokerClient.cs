using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Core;

namespace TeamsSupport.Agent;

public sealed class BrokerClient(
    HttpClient client,
    AgentSettings settings,
    TokenCredential credential)
{
    public async Task<JsonElement> GetAsync(
        string path, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            HttpMethod.Get, path, null, cancellationToken);
        return await ReadJsonAsync(response, cancellationToken);
    }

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

    public async Task<(byte[] Bytes, string ContentType)> CaptureAsync(
        string sessionId, string commandId, CancellationToken cancellationToken = default)
    {
        var path = $"/internal/sessions/{sessionId}";
        using var response = await SendAsync(
            HttpMethod.Post, $"{path}/capture", new { commandId }, cancellationToken);
        var type = response.Content.Headers.ContentType?.MediaType;
        if (type is not ("image/jpeg" or "image/png"))
        {
            throw new InvalidDataException(
                "The screenshot response had an invalid content type.");
        }
        var ids = response.Headers.TryGetValues("X-Capture-Id", out var values)
            ? values.ToArray() : [];
        if (ids.Length != 1 || !Guid.TryParse(ids[0], out var captureId))
        {
            throw new InvalidDataException(
                "The screenshot response did not identify its capture.");
        }
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        SupportModel.ValidateImage(bytes, type);
        await PostAsync(
            $"{path}/commands/{commandId}/captures/{captureId:D}/ack",
            new { }, cancellationToken);
        return (bytes, type);
    }

    public async Task<CapturedPage> CaptureAsync(
        string path, object body, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            HttpMethod.Post, path, body, cancellationToken);
        var type = response.Content.Headers.ContentType?.MediaType;
        if (type is "image/jpeg" or "image/png")
        {
            return new CapturedPage(
                await response.Content.ReadAsByteArrayAsync(cancellationToken), type, null);
        }
        if (type != "application/json")
        {
            throw new InvalidDataException("The capture response has an invalid content type.");
        }
        var capture = await ReadJsonAsync(response, cancellationToken);
        var contentType = capture.GetProperty("contentType").GetString();
        var text = capture.GetProperty("pageText").GetString();
        if (contentType is not ("image/jpeg" or "image/png") ||
            text is null || text.Length > 20000)
        {
            throw new InvalidDataException("The captured page is invalid.");
        }
        try
        {
            return new CapturedPage(
                Convert.FromBase64String(capture.GetProperty("image").GetString()!),
                contentType, text,
                capture.TryGetProperty("overview", out var overview) &&
                overview.ValueKind == JsonValueKind.String
                    ? Convert.FromBase64String(overview.GetString()!) : null);
        }
        catch (FormatException error)
        {
            throw new InvalidDataException("The captured screenshot is invalid.", error);
        }
    }

    public async Task<HttpStatusCode> TryPostAsync(
        string path, object body, CancellationToken cancellationToken = default)
    {
        using var request = await CreateRequestAsync(
            HttpMethod.Post, path, body, cancellationToken);
        using var response = await client.SendAsync(request, cancellationToken);
        return response.StatusCode;
    }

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

    private async Task<HttpRequestMessage> CreateRequestAsync(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken)
    {
        var useEntra = settings.BrokerUrl.Scheme == Uri.UriSchemeHttps;
        var token = useEntra ? null : settings.LocalServiceToken;
        if (token is null)
        {
            token = (await credential.GetTokenAsync(
                new TokenRequestContext(
                    [$"{settings.ApiClientId}/.default"]),
                cancellationToken)).Token;
        }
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

public sealed class BrokerException(HttpStatusCode statusCode) : Exception
{
    public HttpStatusCode StatusCode { get; } = statusCode;
}

public sealed record CapturedPage(
    byte[] Bytes, string ContentType, string? PageText, byte[]? Overview = null);
