using System.Net;
using Azure.Core;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SkiaSharp;

namespace TeamsSupport.ScreenSpecialist;

public sealed record ScreenCapture(
    byte[] Bytes, string ContentType, byte[]? Overview = null, string? PageText = null);

public interface IScreenCaptureClient
{
    Task<ScreenCapture> CaptureAsync(
        string sessionId,
        string commandId,
        CancellationToken cancellationToken = default);
}

public sealed class ScreenBrokerClient(
    HttpClient client,
    ScreenSpecialistSettings settings,
    TokenCredential credential) : IScreenCaptureClient, IAsyncDisposable
{
    private readonly SemaphoreSlim _mcpLock = new(1, 1);
    private McpClient? _cachedMcpClient;
    private DateTimeOffset _cachedTokenExpiresOn = DateTimeOffset.MinValue;

    public async Task<ScreenCapture> CaptureAsync(
        string sessionId,
        string commandId,
        CancellationToken cancellationToken = default)
    {
        CallToolResult result;
        try
        {
            var mcpClient = await GetOrCreateClientAsync(cancellationToken);
            result = await CallCaptureToolAsync(mcpClient, sessionId, commandId, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or McpException)
        {
            await ResetClientAsync();
            var mcpClient = await GetOrCreateClientAsync(cancellationToken);
            result = await CallCaptureToolAsync(mcpClient, sessionId, commandId, cancellationToken);
        }

        if (result.IsError == true)
        {
            var errorDetail = string.Join(" ", result.Content
                .OfType<TextContentBlock>()
                .Select(block => block.Text)
                .Where(text => !string.IsNullOrWhiteSpace(text)));
            throw new InvalidDataException(string.IsNullOrWhiteSpace(errorDetail)
                ? "The MCP screen capture tool returned an error."
                : $"The MCP screen capture tool returned an error: {errorDetail}");
        }

        var images = result.Content.OfType<ImageContentBlock>().ToList();
        if (images.Count is 0 or > 2)
        {
            throw new InvalidDataException(
                "The MCP screen capture tool must return one or two image content blocks.");
        }
        var pageText = result.Content.OfType<TextContentBlock>().SingleOrDefault()?.Text;
        if (pageText is { Length: > 20000 })
        {
            throw new InvalidDataException("Captured page text is too large.");
        }

        var bytes = images[0].DecodedData.ToArray();
        var contentType = images[0].MimeType;
        ValidateImage(bytes, contentType);
        byte[]? overview = null;
        if (images.Count == 2)
        {
            overview = images[1].DecodedData.ToArray();
            ValidateImage(overview, images[1].MimeType);
        }
        return new ScreenCapture(bytes, contentType, overview, pageText);
    }

    private static ValueTask<CallToolResult> CallCaptureToolAsync(
        McpClient mcpClient,
        string sessionId,
        string commandId,
        CancellationToken cancellationToken) =>
        mcpClient.CallToolAsync(
            "capture_shared_screen",
            new Dictionary<string, object?>
            {
                ["sessionId"] = sessionId,
                ["commandId"] = commandId,
            },
            cancellationToken: cancellationToken);

    private async Task<McpClient> GetOrCreateClientAsync(CancellationToken cancellationToken)
    {
        await _mcpLock.WaitAsync(cancellationToken);
        try
        {
            if (_cachedMcpClient is not null && DateTimeOffset.UtcNow < _cachedTokenExpiresOn)
            {
                return _cachedMcpClient;
            }

            if (_cachedMcpClient is not null)
            {
                await _cachedMcpClient.DisposeAsync();
                _cachedMcpClient = null;
            }

            var endpoint = settings.McpEndpoint ?? new Uri(settings.BrokerUrl, "/internal/mcp");
            var useEntraForMcp = settings.McpEndpoint is not null &&
                settings.McpEndpoint.Scheme == Uri.UriSchemeHttps;
            string token;
            DateTimeOffset expiresOn;
            if (!useEntraForMcp && settings.LocalServiceToken is not null)
            {
                token = settings.LocalServiceToken;
                expiresOn = DateTimeOffset.MaxValue;
            }
            else
            {
                var scope = settings.McpScope ?? $"{settings.ApiClientId}/.default";
                var accessToken = await credential.GetTokenAsync(
                    new TokenRequestContext([scope]),
                    cancellationToken);
                token = accessToken.Token;
                expiresOn = accessToken.ExpiresOn.AddMinutes(-2);
            }

            var transport = new HttpClientTransport(
                new HttpClientTransportOptions
                {
                    Endpoint = endpoint,
                    TransportMode = HttpTransportMode.StreamableHttp,
                    AdditionalHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = $"Bearer {token}",
                    },
                },
                client,
                ownsHttpClient: false);

            // The AI Gateway tool server only negotiates 2025-06-18 and rejects the
            // 2026-07-28 server/discover probe with 400. A pinned version must match
            // exactly or the handshake fails.
            _cachedMcpClient = await McpClient.CreateAsync(
                transport,
                new McpClientOptions { ProtocolVersion = "2025-06-18" },
                cancellationToken: cancellationToken);
            _cachedTokenExpiresOn = expiresOn;
            return _cachedMcpClient;
        }
        finally
        {
            _mcpLock.Release();
        }
    }

    private async Task ResetClientAsync()
    {
        await _mcpLock.WaitAsync();
        try
        {
            if (_cachedMcpClient is not null)
            {
                await _cachedMcpClient.DisposeAsync();
                _cachedMcpClient = null;
            }
            _cachedTokenExpiresOn = DateTimeOffset.MinValue;
        }
        finally
        {
            _mcpLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ResetClientAsync();
        _mcpLock.Dispose();
    }

    public static void ValidateImage(byte[] data, string contentType)
    {
        if (data.Length is 0 or > 4 * 1024 * 1024 ||
            contentType is not ("image/jpeg" or "image/png"))
        {
            throw new InvalidDataException(
                "Invalid screenshot format or size.");
        }

        using var imageData = SKData.CreateCopy(data);
        using var codec = SKCodec.Create(imageData);
        var expected = contentType == "image/png"
            ? SKEncodedImageFormat.Png
            : SKEncodedImageFormat.Jpeg;
        if (codec is null || codec.EncodedFormat != expected ||
            Math.Max(codec.Info.Width, codec.Info.Height) > 1920 ||
            codec.Info.Width < 1 || codec.Info.Height < 1)
        {
            throw new InvalidDataException(
                "Invalid screenshot dimensions or content.");
        }
    }
}

public sealed class ScreenBrokerException(HttpStatusCode statusCode)
    : Exception($"Broker returned HTTP {(int)statusCode}.")
{
    public HttpStatusCode StatusCode { get; } = statusCode;
}
