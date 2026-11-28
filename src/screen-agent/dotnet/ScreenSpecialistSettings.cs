namespace TeamsSupport.ScreenSpecialist;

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
    public static ScreenSpecialistSettings Load(IConfiguration configuration)
    {
        string Required(string name) =>
            configuration[name]?.Trim() is { Length: > 0 } value
                ? value
                : throw new InvalidOperationException(
                    $"Missing required configuration: {name}");

        var mode = configuration["SUPPORT_LOCAL"] ?? "0";
        if (mode is not ("0" or "1"))
        {
            throw new InvalidOperationException("SUPPORT_LOCAL must be 0 or 1.");
        }

        var local = mode == "1";
        var serviceToken = local ? Required("LOCAL_SERVICE_TOKEN") : null;
        if (serviceToken is not null && serviceToken.Length < 64)
        {
            throw new InvalidOperationException(
                "LOCAL_SERVICE_TOKEN must contain at least 64 characters.");
        }

        var broker = new Uri(Required("BROKER_URL").TrimEnd('/'));
        var model = new Uri(Required("MODEL_ENDPOINT").TrimEnd('/') + "/");
        if (model.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("MODEL_ENDPOINT must use HTTPS.");
        }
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

        Uri? mcpEndpoint = null;
        string? mcpScope = null;
        var rawMcpEndpoint = configuration["MCP_ENDPOINT"]?.Trim();
        if (!string.IsNullOrEmpty(rawMcpEndpoint))
        {
            mcpEndpoint = new Uri(rawMcpEndpoint);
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

            var configuredScope = configuration["MCP_SCOPE"]?.Trim();
            mcpScope = !string.IsNullOrEmpty(configuredScope)
                ? configuredScope
                : mcpEndpoint.Host.EndsWith(".ai.gateway.azure.com", StringComparison.OrdinalIgnoreCase)
                    ? "https://ai.gateway.azure.com/.default"
                    : $"{Required("API_CLIENT_ID")}/.default";
        }

        var sessionDir = configuration["SCREEN_SESSION_STORE_DIR"]?.Trim();
        return new ScreenSpecialistSettings(
            Required("TENANT_ID"),
            Required("API_CLIENT_ID"),
            broker,
            model,
            configuration["MODEL_DEPLOYMENT"] ?? "gpt-5.4",
            local,
            serviceToken,
            string.IsNullOrWhiteSpace(sessionDir) ? null : sessionDir,
            mcpEndpoint,
            mcpScope);
    }
}
