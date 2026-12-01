using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace TeamsSupport.Web;

/// <summary>
/// Authenticates callers from the <c>X-MS-CLIENT-PRINCIPAL</c> header that App Service Easy Auth
/// injects after validating the browser session or bearer token. The header is trusted only when
/// App Service reports Easy Auth as enabled, because only then does the platform strip any
/// client-supplied copy.
/// </summary>
public sealed class EasyAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptions<BrokerAuthOptions> brokerOptions)
    : AuthenticationHandler<AuthenticationSchemeOptions>(schemeOptions, logger, encoder)
{
    /// <summary>The authentication scheme name.</summary>
    public const string SchemeName = "EasyAuth";

    /// <summary>The header carrying the base64 JSON client principal.</summary>
    public const string PrincipalHeader = "X-MS-CLIENT-PRINCIPAL";

    private const int MaximumHeaderLength = 32 * 1024;

    /// <inheritdoc />
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!brokerOptions.Value.EasyAuthEnabled)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }
        var header = Request.Headers[PrincipalHeader].ToString();
        if (string.IsNullOrEmpty(header))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }
        var claims = ReadClaims(header);
        return Task.FromResult(claims is null
            ? AuthenticateResult.Fail("The Easy Auth client principal is malformed.")
            : AuthenticateResult.Success(Ticket(claims)));
    }

    /// <summary>Decodes the header into normalized broker claims, or null when it is malformed.</summary>
    public static IReadOnlyList<Claim>? ReadClaims(string header)
    {
        if (header.Length > MaximumHeaderLength)
        {
            return null;
        }
        try
        {
            var principal = JsonSerializer.Deserialize<ClientPrincipal>(Convert.FromBase64String(header));
            return principal?.Claims is null ? null : Normalize(principal.Claims);
        }
        catch (Exception error) when (error is FormatException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Keeps only the claims the broker understands, under their short names.</summary>
    private static List<Claim> Normalize(IEnumerable<ClientPrincipalClaim> claims) =>
        claims
            .Select(claim => (Type: BrokerClaimTypes.Normalize(claim.Type), claim.Value))
            .Where(claim => claim.Type is not null && !string.IsNullOrEmpty(claim.Value))
            .Select(claim => new Claim(claim.Type!, claim.Value!))
            .ToList();

    /// <summary>Wraps the claims in a ticket for this scheme.</summary>
    private AuthenticationTicket Ticket(IEnumerable<Claim> claims) =>
        new(new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName)), SchemeName);

    /// <summary>The Easy Auth client principal document.</summary>
    private sealed record ClientPrincipal(
        [property: JsonPropertyName("auth_typ")] string? AuthenticationType,
        [property: JsonPropertyName("claims")] List<ClientPrincipalClaim>? Claims);

    /// <summary>One claim in the Easy Auth client principal document.</summary>
    private sealed record ClientPrincipalClaim(
        [property: JsonPropertyName("typ")] string? Type,
        [property: JsonPropertyName("val")] string? Value);
}
