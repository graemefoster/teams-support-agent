namespace TeamsSupport.ScreenSpecialist;

/// <summary>
/// Validated runtime settings for the screen specialist, loaded from configuration at startup.
/// </summary>
public sealed record ScreenSpecialistSettings(
    string TenantId,
    string ApiClientId,
    Uri BrokerUrl,
    Uri ModelEndpoint,
    string ModelDeployment,
    bool Local,
    string? LocalServiceToken,
    string? SessionStoreDirectory,
    Uri? McpEndpoint = null,
    string? McpScope = null)
{
    /// <summary>
    /// Loads and validates settings, failing fast with <see cref="InvalidOperationException"/>
    /// on missing or insecure values.
    /// </summary>
    public static ScreenSpecialistSettings Load(IConfiguration configuration)
    {
        var local = ReadLocalMode(configuration);
        var serviceToken = local ? ReadLocalServiceToken(configuration) : null;
        var broker = new Uri(Required(configuration, "BROKER_URL").TrimEnd('/'));
        var model = ReadModelEndpoint(configuration);
        ValidateBrokerUrl(broker, local);
        var mcpEndpoint = ReadMcpEndpoint(configuration, local);
        var mcpScope = mcpEndpoint is null ? null : ResolveMcpScope(configuration, mcpEndpoint);

        var sessionDir = configuration["SCREEN_SESSION_STORE_DIR"]?.Trim();
        return new ScreenSpecialistSettings(
            Required(configuration, "TENANT_ID"),
            Required(configuration, "API_CLIENT_ID"),
            broker,
            model,
            configuration["MODEL_DEPLOYMENT"] ?? "gpt-5.4",
            local,
            serviceToken,
            string.IsNullOrWhiteSpace(sessionDir) ? null : sessionDir,
            mcpEndpoint,
            mcpScope);
    }

    private static string Required(IConfiguration configuration, string name) =>
        configuration[name]?.Trim() is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException(
                $"Missing required configuration: {name}");

    /// <summary>
    /// Reads <c>SUPPORT_LOCAL</c> ("0" or "1", default "0") and returns whether local mode is on.
    /// </summary>
    private static bool ReadLocalMode(IConfiguration configuration)
    {
        var mode = configuration["SUPPORT_LOCAL"] ?? "0";
        if (mode is not ("0" or "1"))
        {
            throw new InvalidOperationException("SUPPORT_LOCAL must be 0 or 1.");
        }
        return mode == "1";
    }

    /// <summary>
    /// Reads the local-mode service token, which must be at least 64 characters.
    /// </summary>
    private static string ReadLocalServiceToken(IConfiguration configuration)
    {
        var serviceToken = Required(configuration, "LOCAL_SERVICE_TOKEN");
        if (serviceToken.Length < 64)
        {
            throw new InvalidOperationException(
                "LOCAL_SERVICE_TOKEN must contain at least 64 characters.");
        }
        return serviceToken;
    }

    /// <summary>
    /// Reads the HTTPS model endpoint, normalised to end with a single slash.
    /// </summary>
    private static Uri ReadModelEndpoint(IConfiguration configuration)
    {
        var model = new Uri(Required(configuration, "MODEL_ENDPOINT").TrimEnd('/') + "/");
        if (model.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("MODEL_ENDPOINT must use HTTPS.");
        }
        return model;
    }

    /// <summary>
    /// Rejects broker URLs with user info or fragments, and requires HTTPS except for loopback
    /// HTTP in local mode.
    /// </summary>
    private static void ValidateBrokerUrl(Uri broker, bool local)
    {
        if (!string.IsNullOrEmpty(broker.UserInfo) || !string.IsNullOrEmpty(broker.Fragment))
        {
            throw new InvalidOperationException("Invalid broker URL.");
        }
        if (local)
        {
            var isLoopbackHttp = broker.Scheme == Uri.UriSchemeHttp &&
                broker.Host is ("localhost" or "127.0.0.1" or "::1");
            if (!isLoopbackHttp && broker.Scheme != Uri.UriSchemeHttps)
            {
                throw new InvalidOperationException(
                    "Local broker must use loopback HTTP or HTTPS.");
            }
        }
        else if (broker.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("BROKER_URL must use HTTPS.");
        }
    }

    /// <summary>
    /// Reads the optional <c>MCP_ENDPOINT</c>, which must be HTTPS (or loopback HTTP in local
    /// mode) without user info or a fragment.
    /// </summary>
    private static Uri? ReadMcpEndpoint(IConfiguration configuration, bool local)
    {
        var rawMcpEndpoint = configuration["MCP_ENDPOINT"]?.Trim();
        if (string.IsNullOrEmpty(rawMcpEndpoint))
        {
            return null;
        }

        var mcpEndpoint = new Uri(rawMcpEndpoint);
        if (!string.IsNullOrEmpty(mcpEndpoint.UserInfo) ||
            !string.IsNullOrEmpty(mcpEndpoint.Fragment))
        {
            throw new InvalidOperationException("Invalid MCP_ENDPOINT.");
        }
        if (mcpEndpoint.Scheme != Uri.UriSchemeHttps &&
            !(local && mcpEndpoint.Scheme == Uri.UriSchemeHttp && mcpEndpoint.IsLoopback))
        {
            throw new InvalidOperationException("MCP_ENDPOINT must use HTTPS.");
        }
        return mcpEndpoint;
    }

    /// <summary>
    /// Returns <c>MCP_SCOPE</c> when set; otherwise the AI Gateway scope for gateway hosts, or
    /// the broker API's default scope.
    /// </summary>
    private static string ResolveMcpScope(IConfiguration configuration, Uri mcpEndpoint)
    {
        var configuredScope = configuration["MCP_SCOPE"]?.Trim();
        if (!string.IsNullOrEmpty(configuredScope))
        {
            return configuredScope;
        }
        return mcpEndpoint.Host.EndsWith(".ai.gateway.azure.com", StringComparison.OrdinalIgnoreCase)
            ? "https://ai.gateway.azure.com/.default"
            : $"{Required(configuration, "API_CLIENT_ID")}/.default";
    }
}
