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

/// <summary>
/// Captures the user's shared browser tab by calling the broker's <c>capture_shared_screen</c>
/// MCP tool, caching one authenticated MCP client until its bearer token nears expiry.
/// </summary>
public sealed class ScreenBrokerClient(
    HttpClient client,
    ScreenSpecialistSettings settings,
    TokenCredential credential) : IScreenCaptureClient, IAsyncDisposable
{
    /// <summary>
    /// MCP protocol version pinned for the AI Gateway tool server, which only negotiates
    /// 2025-06-18 and rejects the 2026-07-28 server/discover probe with 400. A pinned version
    /// must match exactly or the handshake fails.
    /// </summary>
    private const string GatewayProtocolVersion = "2025-06-18";

    private const int MaxPageTextLength = 20000;

    private readonly SemaphoreSlim _mcpLock = new(1, 1);
    private McpClient? _cachedMcpClient;
    private DateTimeOffset _cachedTokenExpiresOn = DateTimeOffset.MinValue;

    /// <summary>
    /// Captures the shared screen for an authorized support command and returns validated
    /// screenshot(s) and optional page text.
    /// </summary>
    public async Task<ScreenCapture> CaptureAsync(
        string sessionId,
        string commandId,
        CancellationToken cancellationToken = default)
    {
        var result = await CallCaptureToolWithRetryAsync(sessionId, commandId, cancellationToken);
        ThrowIfToolError(result);
        return ParseCaptureResult(result);
    }

    /// <summary>
    /// Calls the capture tool, retrying once on a fresh MCP client after a transport or
    /// protocol failure (for example a stale session on the cached client).
    /// </summary>
    private async Task<CallToolResult> CallCaptureToolWithRetryAsync(
        string sessionId,
        string commandId,
        CancellationToken cancellationToken)
    {
        try
        {
            var mcpClient = await GetOrCreateClientAsync(cancellationToken);
            return await CallCaptureToolAsync(mcpClient, sessionId, commandId, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or McpException)
        {
            await ResetClientAsync();
            var mcpClient = await GetOrCreateClientAsync(cancellationToken);
            return await CallCaptureToolAsync(mcpClient, sessionId, commandId, cancellationToken);
        }
    }

    /// <summary>
    /// Throws when the tool reported an error, including any text detail it returned.
    /// </summary>
    private static void ThrowIfToolError(CallToolResult result)
    {
        if (result.IsError != true)
        {
            return;
        }

        var errorDetail = string.Join(" ", result.Content
            .OfType<TextContentBlock>()
            .Select(block => block.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text)));
        throw new InvalidDataException(string.IsNullOrWhiteSpace(errorDetail)
            ? "The MCP screen capture tool returned an error."
            : $"The MCP screen capture tool returned an error: {errorDetail}");
    }

    /// <summary>
    /// Extracts and validates the visible-area screenshot, the optional full-page overview and
    /// the optional page text from a successful tool result.
    /// </summary>
    private static ScreenCapture ParseCaptureResult(CallToolResult result)
    {
        var images = result.Content.OfType<ImageContentBlock>().ToList();
        if (images.Count is 0 or > 2)
        {
            throw new InvalidDataException(
                "The MCP screen capture tool must return one or two image content blocks.");
        }
        var pageText = result.Content.OfType<TextContentBlock>().SingleOrDefault()?.Text;
        if (pageText is { Length: > MaxPageTextLength })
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

    /// <summary>
    /// Returns the cached MCP client while its token is still valid; otherwise disposes it and
    /// connects a new client with a freshly acquired bearer token.
    /// </summary>
    private async Task<McpClient> GetOrCreateClientAsync(CancellationToken cancellationToken)
    {
        await _mcpLock.WaitAsync(cancellationToken);
        try
        {
            if (_cachedMcpClient is not null && DateTimeOffset.UtcNow < _cachedTokenExpiresOn)
            {
                return _cachedMcpClient;
            }

            await DisposeCachedClientAsync();
            var (token, expiresOn) = await AcquireBearerTokenAsync(cancellationToken);
            _cachedMcpClient = await McpClient.CreateAsync(
                CreateTransport(token),
                new McpClientOptions { ProtocolVersion = GatewayProtocolVersion },
                cancellationToken: cancellationToken);
            _cachedTokenExpiresOn = expiresOn;
            return _cachedMcpClient;
        }
        finally
        {
            _mcpLock.Release();
        }
    }

    /// <summary>
    /// Returns the bearer token for the MCP endpoint and the time the client should be renewed.
    /// HTTPS MCP endpoints use Entra; otherwise the local service token is used when configured.
    /// Entra tokens are renewed two minutes before they expire.
    /// </summary>
    private async Task<(string Token, DateTimeOffset ExpiresOn)> AcquireBearerTokenAsync(
        CancellationToken cancellationToken)
    {
        var useEntraForMcp = settings.McpEndpoint is not null &&
            settings.McpEndpoint.Scheme == Uri.UriSchemeHttps;
        if (!useEntraForMcp && settings.LocalServiceToken is not null)
        {
            return (settings.LocalServiceToken, DateTimeOffset.MaxValue);
        }

        var scope = settings.McpScope ?? $"{settings.ApiClientId}/.default";
        var accessToken = await credential.GetTokenAsync(
            new TokenRequestContext([scope]),
            cancellationToken);
        return (accessToken.Token, accessToken.ExpiresOn.AddMinutes(-2));
    }

    /// <summary>
    /// Creates a Streamable HTTP transport to the configured MCP endpoint, or to the broker's
    /// internal MCP route when none is configured, authenticated with the given bearer token.
    /// </summary>
    private HttpClientTransport CreateTransport(string token) =>
        new(
            new HttpClientTransportOptions
            {
                Endpoint = settings.McpEndpoint ?? new Uri(settings.BrokerUrl, "/internal/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Authorization"] = $"Bearer {token}",
                },
            },
            client,
            ownsHttpClient: false);

    /// <summary>
    /// Disposes the cached MCP client and forces the next call to reconnect.
    /// </summary>
    private async Task ResetClientAsync()
    {
        await _mcpLock.WaitAsync();
        try
        {
            await DisposeCachedClientAsync();
            _cachedTokenExpiresOn = DateTimeOffset.MinValue;
        }
        finally
        {
            _mcpLock.Release();
        }
    }

    /// <summary>
    /// Disposes and clears the cached MCP client, if any. Callers must hold the MCP lock.
    /// </summary>
    private async Task DisposeCachedClientAsync()
    {
        if (_cachedMcpClient is not null)
        {
            await _cachedMcpClient.DisposeAsync();
            _cachedMcpClient = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ResetClientAsync();
        _mcpLock.Dispose();
    }

    /// <summary>
    /// Validates that a screenshot is a non-empty JPEG or PNG of at most 4 MiB whose decoded
    /// format matches its declared content type and whose longest side is at most 1920 pixels.
    /// </summary>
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
