using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace TeamsSupport.Web;

/// <summary>
/// Base for local development identities. They apply only when local callers are allowed
/// (see <see cref="BrokerAuthOptions.LocalCallersAllowed"/>) and the request arrives over loopback.
/// </summary>
public abstract class LocalAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptions<BrokerAuthOptions> brokerOptions)
    : AuthenticationHandler<AuthenticationSchemeOptions>(schemeOptions, logger, encoder)
{
    /// <summary>The validated caller identity settings.</summary>
    protected BrokerAuthOptions Settings => brokerOptions.Value;

    /// <inheritdoc />
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
        Task.FromResult(Settings.LocalCallersAllowed && IsLoopback(Context.Connection.RemoteIpAddress)
            ? AuthenticateLocal()
            : AuthenticateResult.NoResult());

    /// <summary>Authenticates a loopback request in local development.</summary>
    protected abstract AuthenticateResult AuthenticateLocal();

    /// <summary>Builds a ticket for a principal with the given broker claims.</summary>
    protected AuthenticateResult Success(params Claim[] claims) =>
        AuthenticateResult.Success(new AuthenticationTicket(
            new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name));

    /// <summary>True only for a known loopback peer address.</summary>
    private static bool IsLoopback(IPAddress? address) =>
        address is not null &&
        IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
}

/// <summary>
/// Accepts the local orchestrator's <c>LOCAL_SERVICE_TOKEN</c> bearer as the configured agent
/// principal, comparing in fixed time.
/// </summary>
public sealed class LocalServiceAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptions<BrokerAuthOptions> brokerOptions)
    : LocalAuthHandler(schemeOptions, logger, encoder, brokerOptions)
{
    /// <summary>The authentication scheme name.</summary>
    public const string SchemeName = "LocalService";

    private const string BearerPrefix = "Bearer ";

    /// <inheritdoc />
    protected override AuthenticateResult AuthenticateLocal()
    {
        var authorization = Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(Settings.LocalServiceToken) ||
            !authorization.StartsWith(BearerPrefix, StringComparison.Ordinal))
        {
            return AuthenticateResult.NoResult();
        }
        return MatchesLocalToken(authorization[BearerPrefix.Length..])
            ? Success(AgentClaims())
            : AuthenticateResult.Fail("The local service token is invalid.");
    }

    /// <summary>The claims an app-only token for the orchestrator would carry.</summary>
    private Claim[] AgentClaims() =>
    [
        new(BrokerClaimTypes.ObjectId, Settings.AgentPrincipalId),
        new(BrokerClaimTypes.TenantId, Settings.TenantId),
        new(BrokerClaimTypes.IdentityType, "app"),
        .. string.IsNullOrEmpty(Settings.AgentClientId)
            ? Array.Empty<Claim>()
            : [new Claim(BrokerClaimTypes.ClientAppId, Settings.AgentClientId)],
    ];

    /// <summary>Compares the presented token with the configured one without leaking timing.</summary>
    private bool MatchesLocalToken(string presented) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)),
            SHA256.HashData(Encoding.UTF8.GetBytes(Settings.LocalServiceToken!)));
}

/// <summary>
/// Simulates the signed-in companion user (<c>LOCAL_USER_ID</c> in <c>LOCAL_TENANT_ID</c>)
/// for loopback requests during local development, standing in for Easy Auth.
/// </summary>
public sealed class LocalUserAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptions<BrokerAuthOptions> brokerOptions)
    : LocalAuthHandler(schemeOptions, logger, encoder, brokerOptions)
{
    /// <summary>The authentication scheme name.</summary>
    public const string SchemeName = "LocalUser";

    /// <inheritdoc />
    protected override AuthenticateResult AuthenticateLocal() =>
        Success(
            new Claim(BrokerClaimTypes.ObjectId, Settings.LocalUserId),
            new Claim(BrokerClaimTypes.TenantId, Settings.EffectiveLocalTenantId),
            new Claim(BrokerClaimTypes.IdentityType, "user"));
}
