using System.Security.Claims;

namespace TeamsSupport.Web;

/// <summary>
/// Normalized claim types the broker's authentication handlers emit, independent of whether
/// Easy Auth reported the long schema URI or the short JWT claim name.
/// </summary>
public static class BrokerClaimTypes
{
    /// <summary>Entra object ID of the caller.</summary>
    public const string ObjectId = "oid";

    /// <summary>Entra tenant ID of the caller.</summary>
    public const string TenantId = "tid";

    /// <summary>Delegated scopes; absent on app-only tokens and browser sign-in sessions.</summary>
    public const string Scope = "scp";

    /// <summary>Client application that requested the token (<c>appid</c> or <c>azp</c>).</summary>
    public const string ClientAppId = "appid";

    /// <summary>Token identity type: <c>app</c> or <c>user</c> when the tenant emits it.</summary>
    public const string IdentityType = "idtyp";

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["http://schemas.microsoft.com/identity/claims/objectidentifier"] = ObjectId,
        ["oid"] = ObjectId,
        ["http://schemas.microsoft.com/identity/claims/tenantid"] = TenantId,
        ["tid"] = TenantId,
        ["http://schemas.microsoft.com/identity/claims/scope"] = Scope,
        ["scp"] = Scope,
        ["appid"] = ClientAppId,
        ["azp"] = ClientAppId,
        ["idtyp"] = IdentityType,
    };

    /// <summary>Maps an incoming claim type onto a broker claim type, or null when the broker ignores it.</summary>
    public static string? Normalize(string? type) =>
        type is not null && Aliases.TryGetValue(type, out var normalized) ? normalized : null;
}

/// <summary>Reads the broker's normalized claims from an authenticated principal.</summary>
public static class BrokerCaller
{
    /// <summary>The caller's object ID, or an empty string.</summary>
    public static string ObjectId(this ClaimsPrincipal principal) =>
        principal.FindFirstValue(BrokerClaimTypes.ObjectId) ?? "";

    /// <summary>The caller's tenant ID, or an empty string.</summary>
    public static string TenantId(this ClaimsPrincipal principal) =>
        principal.FindFirstValue(BrokerClaimTypes.TenantId) ?? "";

    /// <summary>The client application ID that obtained the token, or an empty string.</summary>
    public static string ClientAppId(this ClaimsPrincipal principal) =>
        principal.FindFirstValue(BrokerClaimTypes.ClientAppId) ?? "";

    /// <summary>
    /// True for app-only (service) tokens: explicitly typed <c>app</c>, or a token with a
    /// requesting client but no delegated scope. Browser sign-in sessions carry neither.
    /// </summary>
    public static bool IsAppOnly(this ClaimsPrincipal principal) =>
        principal.FindFirstValue(BrokerClaimTypes.IdentityType) is "app" ||
        !principal.HasClaim(claim => claim.Type == BrokerClaimTypes.Scope) &&
        principal.HasClaim(claim => claim.Type == BrokerClaimTypes.ClientAppId);

    /// <summary>True when the delegated token grants <paramref name="scope"/>.</summary>
    public static bool HasScope(this ClaimsPrincipal principal, string scope) =>
        (principal.FindFirstValue(BrokerClaimTypes.Scope) ?? "")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Contains(scope, StringComparer.Ordinal);

    /// <summary>The session owner (tenant and user) the companion acts as.</summary>
    public static Owner ToOwner(this ClaimsPrincipal principal) =>
        new(principal.TenantId(), principal.ObjectId());
}
