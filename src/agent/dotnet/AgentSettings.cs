namespace TeamsSupport.Agent;

public sealed record AgentSettings(
    string TenantId,
    string ApiClientId,
    Uri BrokerUrl,
    Uri ModelEndpoint,
    string ModelDeployment,
    Uri PublicUrl,
    bool Local,
    string? LocalServiceToken,
    string BotClientId)
{
    public PlaygroundSettings? Playground { get; init; }

    public static AgentSettings Load(IConfiguration configuration)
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
        var publicUrl = new Uri(Required("PUBLIC_URL").TrimEnd('/'));
        if (model.Scheme != Uri.UriSchemeHttps || publicUrl.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Service URLs must use HTTPS.");
        }
        if (!string.IsNullOrEmpty(broker.UserInfo) || !string.IsNullOrEmpty(broker.Fragment))
        {
            throw new InvalidOperationException("Invalid broker URL.");
        }
        if (local)
        {
            if (broker.Scheme != Uri.UriSchemeHttp ||
                broker.Host is not ("localhost" or "127.0.0.1" or "::1"))
            {
                throw new InvalidOperationException(
                    "Local broker must use loopback HTTP.");
            }
        }
        else if (broker.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Service URLs must use HTTPS.");
        }

        const string connection = "Connections:ServiceConnection:Settings";
        var botClientId = Required($"{connection}:ClientId");
        var authType = Required($"{connection}:AuthType");
        if (authType != (local ? "ClientSecret" : "IdentityProxyManager"))
        {
            throw new InvalidOperationException(
                "ServiceConnection AuthType must match SUPPORT_LOCAL.");
        }
        _ = Required($"{connection}:AuthorityEndpoint");
        if (local)
        {
            _ = Required($"{connection}:ClientSecret");
        }
        return new AgentSettings(
            Required("TENANT_ID"),
            Required("API_CLIENT_ID"),
            broker,
            model,
            configuration["MODEL_DEPLOYMENT"] ?? "gpt-5.4",
            publicUrl,
            local,
            serviceToken,
            botClientId)
        {
            Playground = PlaygroundSettings.Load(configuration, local),
        };
    }
}
