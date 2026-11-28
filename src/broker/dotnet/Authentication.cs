using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace TeamsSupport.Web;

public sealed record AuthConfiguration(
    string TenantId,
    string ClientId,
    string ResourceUri,
    string AgentPrincipalId,
    string? AgentClientId,
    IReadOnlySet<string>? AdditionalServicePrincipalIds = null,
    IReadOnlySet<string>? DevServiceUserIds = null)
{
    public static bool SupportsResourceUri(
        string value, string clientId, string? agentClientId) =>
        value.StartsWith("api://", StringComparison.Ordinal) &&
        value.Length <= 512 &&
        (value.EndsWith($"/{clientId}", StringComparison.Ordinal) ||
         !string.IsNullOrEmpty(agentClientId) &&
         value.EndsWith($"/botid-{agentClientId}", StringComparison.Ordinal));
}

public sealed class Authenticator
{
    public const string CompanionCookieName = "support_companion";
    private readonly ConfigurationManager<OpenIdConnectConfiguration> _metadata;
    private readonly JsonWebTokenHandler _handler = new();
    private readonly byte[]? _localServiceToken;
    private readonly byte[] _companionSecret;
    private readonly AuthConfiguration _configuration;

    public Authenticator(
        AuthConfiguration configuration,
        string? localServiceToken,
        string companionSessionSecret)
    {
        if (localServiceToken is not null && localServiceToken.Length < 64)
        {
            throw new InvalidOperationException("LOCAL_SERVICE_TOKEN must contain at least 64 characters.");
        }
        if (companionSessionSecret.Length < 64)
        {
            throw new InvalidOperationException(
                "COMPANION_SESSION_SECRET must contain at least 64 characters.");
        }

        _configuration = configuration;
        _localServiceToken = localServiceToken is null ? null : Encoding.UTF8.GetBytes(localServiceToken);
        _companionSecret = Encoding.UTF8.GetBytes(companionSessionSecret);
        _metadata = new ConfigurationManager<OpenIdConnectConfiguration>(
            $"https://login.microsoftonline.com/{configuration.TenantId}/v2.0/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever());
    }

    public async Task<Owner> AuthenticateAsync(
        string? authorization, bool service, CancellationToken cancellationToken = default)
    {
        try
        {
            if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.Ordinal) ||
                authorization.Length > 20_000)
            {
                throw new SecurityTokenException();
            }

            var token = authorization[7..];
            if (service && _localServiceToken is not null)
            {
                var actual = Encoding.UTF8.GetBytes(token);
                if (actual.Length != _localServiceToken.Length ||
                    !CryptographicOperations.FixedTimeEquals(actual, _localServiceToken))
                {
                    throw new SecurityTokenException();
                }
                return new Owner(_configuration.TenantId, _configuration.AgentPrincipalId);
            }

            var metadata = await _metadata.GetConfigurationAsync(cancellationToken);
            var result = await _handler.ValidateTokenAsync(token, new TokenValidationParameters
            {
                ValidateIssuer = false,
                ValidateAudience = true,
                ValidAudiences =
                [
                    _configuration.ClientId,
                    $"api://{_configuration.ClientId}",
                    _configuration.ResourceUri,
                ],
                ValidateLifetime = true,
                RequireExpirationTime = true,
                RequireSignedTokens = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKeys = metadata.SigningKeys,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                ClockSkew = TimeSpan.FromMinutes(5),
            });
            if (!result.IsValid || result.ClaimsIdentity is null)
            {
                throw result.Exception ?? new SecurityTokenException();
            }

            var identity = result.ClaimsIdentity;
            var version = Claim(identity, "ver");
            var expectedIssuer = version switch
            {
                "1.0" => $"https://sts.windows.net/{_configuration.TenantId}/",
                "2.0" => $"https://login.microsoftonline.com/{_configuration.TenantId}/v2.0",
                _ => null,
            };
            var tenantId = Claim(identity, "tid");
            var objectId = Claim(identity, "oid");
            if (expectedIssuer is null || Claim(identity, "iss") != expectedIssuer ||
                tenantId != _configuration.TenantId || !Guid.TryParse(objectId, out _))
            {
                throw new SecurityTokenException();
            }

            if (service)
            {
                var scopes = identity.FindFirst("scp");
                var client = version == "2.0" ? Claim(identity, "azp") : Claim(identity, "appid");
                var isPrimaryAgent = scopes is null &&
                    objectId == _configuration.AgentPrincipalId &&
                    (_configuration.AgentClientId is null || client == _configuration.AgentClientId);
                var isAdditionalService = scopes is null &&
                    _configuration.AdditionalServicePrincipalIds is not null &&
                    _configuration.AdditionalServicePrincipalIds.Contains(objectId);
                var isDevCliUser = scopes is not null &&
                    _configuration.DevServiceUserIds is not null &&
                    _configuration.DevServiceUserIds.Contains(objectId) &&
                    client == "04b07795-8ddb-461a-bbee-02f9e1bf7b46" &&
                    Claim(identity, "scp").Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Contains("access_as_user", StringComparer.Ordinal);
                if (!isPrimaryAgent && !isAdditionalService && !isDevCliUser)
                {
                    throw new SecurityTokenException();
                }
            }
            else
            {
                var scopes = Claim(identity, "scp").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (!scopes.Contains("access_as_user", StringComparer.Ordinal))
                {
                    throw new SecurityTokenException();
                }
            }

            return new Owner(_configuration.TenantId, objectId);
        }
        catch
        {
            throw new ApiException(401, "unauthorized",
                "A valid access token with the required permissions is required.");
        }
    }

    public string IssueCompanion(Owner owner, int lifetimeSeconds = 2 * 60 * 60)
    {
        if (owner.SessionId is null)
        {
            throw new InvalidOperationException("Companion sessions require a session ID.");
        }

        var payload = Base64UrlEncoder.Encode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = 1,
            tid = owner.TenantId,
            oid = owner.UserId,
            sid = owner.SessionId,
            exp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + lifetimeSeconds,
        }));
        return $"{payload}.{Sign(payload)}";
    }

    public Owner AuthenticateCompanion(string? value)
    {
        try
        {
            if (string.IsNullOrEmpty(value) || value.Length > 2048)
            {
                throw new SecurityTokenException();
            }
            var parts = value.Split('.');
            if (parts.Length != 2)
            {
                throw new SecurityTokenException();
            }

            var actual = Base64UrlEncoder.DecodeBytes(parts[1]);
            var expected = Base64UrlEncoder.DecodeBytes(Sign(parts[0]));
            if (actual.Length != expected.Length ||
                !CryptographicOperations.FixedTimeEquals(actual, expected))
            {
                throw new SecurityTokenException();
            }

            using var document = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(parts[0]));
            var root = document.RootElement;
            var tenantId = root.GetProperty("tid").GetString();
            var objectId = root.GetProperty("oid").GetString();
            var sessionId = root.GetProperty("sid").GetString();
            var expires = root.GetProperty("exp").GetInt64();
            if (root.GetProperty("v").GetInt32() != 1 ||
                tenantId != _configuration.TenantId ||
                !Guid.TryParse(objectId, out _) ||
                !Guid.TryParse(sessionId, out _) ||
                expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            {
                throw new SecurityTokenException();
            }
            return new Owner(_configuration.TenantId, objectId!, sessionId);
        }
        catch
        {
            throw new ApiException(401, "unauthorized", "A valid companion session is required.");
        }
    }

    private string Sign(string payload) =>
        Base64UrlEncoder.Encode(HMACSHA256.HashData(_companionSecret, Encoding.UTF8.GetBytes(payload)));

    private static string Claim(ClaimsIdentity identity, string name) =>
        identity.FindFirst(name)?.Value ?? "";
}
