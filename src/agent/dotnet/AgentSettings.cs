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
    string BotClientId,
    Uri? ScreenSpecialistUrl = null)
{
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
        var localPlayground = local && configuration.GetValue<bool>("Playground:Enabled");
        if (model.Scheme != Uri.UriSchemeHttps ||
            publicUrl.Scheme != Uri.UriSchemeHttps &&
            !(localPlayground && publicUrl.Scheme == Uri.UriSchemeHttp && publicUrl.IsLoopback))
        {
            throw new InvalidOperationException("Service URLs must use HTTPS.");
        }
        if (!string.IsNullOrEmpty(broker.UserInfo) || !string.IsNullOrEmpty(broker.Fragment))
        {
            throw new InvalidOperationException("Invalid broker URL.");
        }
        if (local)
        {
            var isLoopbackHttp = broker.Scheme == Uri.UriSchemeHttp &&
                broker.Host is ("localhost" or "127.0.0.1" or "::1");
            if (!isLoopbackHttp && !(localPlayground && broker.Scheme == Uri.UriSchemeHttps))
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
        // IdentityProxyManager is Foundry hosting; UserManagedIdentity is App Service.
        if (local
            ? authType is not ("ClientSecret" or "WorkloadIdentity")
            : authType is not ("IdentityProxyManager" or "UserManagedIdentity"))
        {
            throw new InvalidOperationException(
                "ServiceConnection AuthType must match SUPPORT_LOCAL.");
        }
        _ = Required($"{connection}:AuthorityEndpoint");
        if (local)
        {
            _ = Required($"{connection}:{(authType == "WorkloadIdentity" ? "FederatedTokenFile" : "ClientSecret")}");
        }

        Uri? screenSpecialistUrl = null;
        var rawSpecialistUrl = configuration["SCREEN_SPECIALIST_URL"]?.Trim();
        if (!string.IsNullOrEmpty(rawSpecialistUrl))
        {
            var parsedSpecialist = new Uri(rawSpecialistUrl);
            screenSpecialistUrl = parsedSpecialist.AbsolutePath.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
                ? parsedSpecialist
                : new Uri(rawSpecialistUrl.TrimEnd('/') + "/");
            if (!string.IsNullOrEmpty(screenSpecialistUrl.UserInfo) ||
                !string.IsNullOrEmpty(screenSpecialistUrl.Fragment))
            {
                throw new InvalidOperationException("Invalid SCREEN_SPECIALIST_URL.");
            }
            if (local)
            {
                if (screenSpecialistUrl.Scheme != Uri.UriSchemeHttp ||
                    screenSpecialistUrl.Host is not ("localhost" or "127.0.0.1" or "::1"))
                {
                    throw new InvalidOperationException(
                        "Local SCREEN_SPECIALIST_URL must use loopback HTTP.");
                }
            }
            else if (screenSpecialistUrl.Scheme != Uri.UriSchemeHttps)
            {
                throw new InvalidOperationException(
                    "SCREEN_SPECIALIST_URL must use HTTPS.");
            }
        }
        else if (local)
        {
            screenSpecialistUrl = new Uri("http://127.0.0.1:8089/");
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
            botClientId,
            screenSpecialistUrl);
    }
}
