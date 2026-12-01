using Microsoft.Extensions.Options;

namespace TeamsSupport.Web;

/// <summary>
/// Caller identity settings, bound from the existing App Service setting names
/// (<c>TENANT_ID</c>, <c>AGENT_PRINCIPAL_ID</c>, ...). App Service Easy Auth validates the
/// tokens; these settings decide which authenticated callers may use which routes.
/// </summary>
public sealed class BrokerAuthOptions
{
    /// <summary>The user the local playground simulates when no <c>LOCAL_USER_ID</c> is set.</summary>
    public const string DefaultLocalUserId = "f8888888-8888-4888-8888-888888888888";

    /// <summary>Entra tenant whose users and services may call the broker.</summary>
    [ConfigurationKeyName("TENANT_ID")]
    public string TenantId { get; set; } = "";

    /// <summary>Object ID of the orchestrator's managed identity, the primary service caller.</summary>
    [ConfigurationKeyName("AGENT_PRINCIPAL_ID")]
    public string AgentPrincipalId { get; set; } = "";

    /// <summary>Optional client ID the orchestrator's tokens must carry in <c>appid</c>/<c>azp</c>.</summary>
    [ConfigurationKeyName("AGENT_CLIENT_ID")]
    public string? AgentClientId { get; set; }

    /// <summary>Comma-separated object IDs of other app-only callers, such as the AI Gateway.</summary>
    [ConfigurationKeyName("ADDITIONAL_SERVICE_PRINCIPAL_IDS")]
    public string? AdditionalServicePrincipalIds { get; set; }

    /// <summary>Comma-separated user object IDs allowed to call internal routes from the Azure CLI.</summary>
    [ConfigurationKeyName("DEV_SERVICE_USER_IDS")]
    public string? DevServiceUserIds { get; set; }

    /// <summary>Set to <c>True</c> by App Service when Easy Auth fronts the app.</summary>
    [ConfigurationKeyName("WEBSITE_AUTH_ENABLED")]
    public string? WebsiteAuthEnabled { get; set; }

    /// <summary><c>1</c> for local development with Azurite and loopback callers.</summary>
    [ConfigurationKeyName("SUPPORT_LOCAL")]
    public string SupportLocal { get; set; } = "0";

    /// <summary>Shared bearer token the local orchestrator sends to internal routes over loopback.</summary>
    [ConfigurationKeyName("LOCAL_SERVICE_TOKEN")]
    public string? LocalServiceToken { get; set; }

    /// <summary>User object ID simulated for loopback companion requests in local development.</summary>
    [ConfigurationKeyName("LOCAL_USER_ID")]
    public string LocalUserId { get; set; } = DefaultLocalUserId;

    /// <summary>Tenant of the simulated local user; defaults to <see cref="TenantId"/>.</summary>
    [ConfigurationKeyName("LOCAL_TENANT_ID")]
    public string? LocalTenantId { get; set; }

    /// <summary>Whether the host runs in the Development environment; set from the host, not configuration.</summary>
    public bool DevelopmentEnvironment { get; set; }

    /// <summary>True only when App Service Easy Auth injects the client principal headers.</summary>
    public bool EasyAuthEnabled =>
        string.Equals(WebsiteAuthEnabled, "True", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Local development identities are honoured only in local mode or the Development
    /// environment, and never when Easy Auth is in front of the app.
    /// </summary>
    public bool LocalCallersAllowed =>
        (SupportLocal == "1" || DevelopmentEnvironment) && !EasyAuthEnabled;

    /// <summary>App-only principals allowed on internal routes.</summary>
    public IReadOnlySet<string> ServicePrincipalIds =>
        ParseIds(AdditionalServicePrincipalIds).Append(AgentPrincipalId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Developer users allowed on internal routes with an Azure CLI delegated token.</summary>
    public IReadOnlySet<string> DevServiceUserIdSet =>
        ParseIds(DevServiceUserIds).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The tenant the simulated local user belongs to.</summary>
    public string EffectiveLocalTenantId =>
        string.IsNullOrWhiteSpace(LocalTenantId) ? TenantId : LocalTenantId;

    /// <summary>Splits a comma-separated identifier list, ignoring blanks.</summary>
    public static IEnumerable<string> ParseIds(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>Fails startup when caller identity settings are missing or malformed.</summary>
public sealed class BrokerAuthOptionsValidator : IValidateOptions<BrokerAuthOptions>
{
    private const int MinimumLocalTokenLength = 64;

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, BrokerAuthOptions options)
    {
        var failures = new List<string>();
        RequireGuid(failures, "TENANT_ID", options.TenantId);
        RequireGuid(failures, "AGENT_PRINCIPAL_ID", options.AgentPrincipalId);
        OptionalGuid(failures, "AGENT_CLIENT_ID", options.AgentClientId);
        OptionalGuid(failures, "LOCAL_TENANT_ID", options.LocalTenantId);
        RequireGuid(failures, "LOCAL_USER_ID", options.LocalUserId);
        RequireGuidList(failures, "ADDITIONAL_SERVICE_PRINCIPAL_IDS", options.AdditionalServicePrincipalIds);
        RequireGuidList(failures, "DEV_SERVICE_USER_IDS", options.DevServiceUserIds);
        ValidateLocalMode(failures, options);
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>Local mode must be explicit and carry a long shared service token.</summary>
    private static void ValidateLocalMode(List<string> failures, BrokerAuthOptions options)
    {
        if (options.SupportLocal is not ("0" or "1"))
        {
            failures.Add("SUPPORT_LOCAL must be 0 or 1.");
        }
        if (options.SupportLocal == "1" &&
            (options.LocalServiceToken?.Length ?? 0) < MinimumLocalTokenLength)
        {
            failures.Add($"LOCAL_SERVICE_TOKEN must contain at least {MinimumLocalTokenLength} characters.");
        }
    }

    /// <summary>Records a failure unless the value is a GUID.</summary>
    private static void RequireGuid(List<string> failures, string name, string? value)
    {
        if (!Guid.TryParse(value, out _))
        {
            failures.Add($"{name} must be a GUID.");
        }
    }

    /// <summary>Records a failure when the value is present but not a GUID.</summary>
    private static void OptionalGuid(List<string> failures, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            RequireGuid(failures, name, value);
        }
    }

    /// <summary>Records a failure unless every comma-separated entry is a GUID.</summary>
    private static void RequireGuidList(List<string> failures, string name, string? value)
    {
        if (BrokerAuthOptions.ParseIds(value).Any(id => !Guid.TryParse(id, out _)))
        {
            failures.Add($"{name} must contain comma-separated GUIDs.");
        }
    }
}
