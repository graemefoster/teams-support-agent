namespace TeamsSupport.Agent;

/// <summary>
/// Validated agent configuration. Local mode (<c>SUPPORT_LOCAL=1</c>) permits loopback
/// HTTP services and a shared service token; hosted mode requires HTTPS and managed
/// identity.
/// </summary>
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
    private const string ServiceConnection = "Connections:ServiceConnection:Settings";

    /// <summary>Reads and validates settings, throwing <see cref="InvalidOperationException"/> for missing or unsafe values.</summary>
    public static AgentSettings Load(IConfiguration configuration)
    {
        var local = ReadLocalMode(configuration);
        var serviceToken = ReadLocalServiceToken(configuration, local);
        var broker = new Uri(Required(configuration, "BROKER_URL").TrimEnd('/'));
        var model = new Uri(Required(configuration, "MODEL_ENDPOINT").TrimEnd('/') + "/");
        var publicUrl = new Uri(Required(configuration, "PUBLIC_URL").TrimEnd('/'));
        var localPlayground = local && configuration.GetValue<bool>("Playground:Enabled");
        ValidateModelAndPublicUrls(model, publicUrl, localPlayground);
        ValidateBrokerUrl(broker, local, localPlayground);
        var botClientId = ValidateServiceConnection(configuration, local);
        var screenSpecialistUrl = ReadScreenSpecialistUrl(configuration, local);

        return new AgentSettings(
            Required(configuration, "TENANT_ID"),
            Required(configuration, "API_CLIENT_ID"),
            broker,
            model,
            configuration["MODEL_DEPLOYMENT"] ?? "gpt-5.4",
            publicUrl,
            local,
            serviceToken,
            botClientId,
            screenSpecialistUrl);
    }

    private static string Required(IConfiguration configuration, string name) =>
        configuration[name]?.Trim() is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException(
                $"Missing required configuration: {name}");

    private static bool ReadLocalMode(IConfiguration configuration)
    {
        var mode = configuration["SUPPORT_LOCAL"] ?? "0";
        if (mode is not ("0" or "1"))
        {
            throw new InvalidOperationException("SUPPORT_LOCAL must be 0 or 1.");
        }
        return mode == "1";
    }

    /// <summary>In local mode, requires a service token of at least 64 characters; hosted mode has none.</summary>
    private static string? ReadLocalServiceToken(IConfiguration configuration, bool local)
    {
        var serviceToken = local ? Required(configuration, "LOCAL_SERVICE_TOKEN") : null;
        if (serviceToken is not null && serviceToken.Length < 64)
        {
            throw new InvalidOperationException(
                "LOCAL_SERVICE_TOKEN must contain at least 64 characters.");
        }
        return serviceToken;
    }

    /// <summary>Requires HTTPS, except that the local Playground may serve its public URL over loopback HTTP.</summary>
    private static void ValidateModelAndPublicUrls(Uri model, Uri publicUrl, bool localPlayground)
    {
        if (model.Scheme != Uri.UriSchemeHttps ||
            publicUrl.Scheme != Uri.UriSchemeHttps &&
            !(localPlayground && publicUrl.Scheme == Uri.UriSchemeHttp && publicUrl.IsLoopback))
        {
            throw new InvalidOperationException("Service URLs must use HTTPS.");
        }
    }

    /// <summary>
    /// Rejects credentials or fragments in the broker URL. Local brokers must be loopback
    /// HTTP (or HTTPS with the Playground); hosted brokers must use HTTPS.
    /// </summary>
    private static void ValidateBrokerUrl(Uri broker, bool local, bool localPlayground)
    {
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
    }

    /// <summary>
    /// Validates the bot's service connection and returns its client ID. Local mode uses
    /// ClientSecret or WorkloadIdentity (with its secret or token file); hosted mode uses
    /// IdentityProxyManager (Foundry hosting) or UserManagedIdentity (App Service).
    /// </summary>
    private static string ValidateServiceConnection(IConfiguration configuration, bool local)
    {
        var botClientId = Required(configuration, $"{ServiceConnection}:ClientId");
        var authType = Required(configuration, $"{ServiceConnection}:AuthType");
        if (local
            ? authType is not ("ClientSecret" or "WorkloadIdentity")
            : authType is not ("IdentityProxyManager" or "UserManagedIdentity"))
        {
            throw new InvalidOperationException(
                "ServiceConnection AuthType must match SUPPORT_LOCAL.");
        }
        _ = Required(configuration, $"{ServiceConnection}:AuthorityEndpoint");
        if (local)
        {
            _ = Required(configuration, $"{ServiceConnection}:{(authType == "WorkloadIdentity" ? "FederatedTokenFile" : "ClientSecret")}");
        }
        return botClientId;
    }

    /// <summary>Reads the optional screen specialist URL, defaulting to loopback port 8089 in local mode.</summary>
    private static Uri? ReadScreenSpecialistUrl(IConfiguration configuration, bool local)
    {
        var rawSpecialistUrl = configuration["SCREEN_SPECIALIST_URL"]?.Trim();
        if (string.IsNullOrEmpty(rawSpecialistUrl))
        {
            return local ? new Uri("http://127.0.0.1:8089/") : null;
        }
        var parsedSpecialist = new Uri(rawSpecialistUrl);
        var screenSpecialistUrl = parsedSpecialist.AbsolutePath.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
            ? parsedSpecialist
            : new Uri(rawSpecialistUrl.TrimEnd('/') + "/");
        ValidateScreenSpecialistUrl(screenSpecialistUrl, local);
        return screenSpecialistUrl;
    }

    /// <summary>Rejects credentials or fragments; requires loopback HTTP locally and HTTPS when hosted.</summary>
    private static void ValidateScreenSpecialistUrl(Uri screenSpecialistUrl, bool local)
    {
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
}
