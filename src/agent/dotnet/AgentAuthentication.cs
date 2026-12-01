using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.Agents.Authentication;
using Microsoft.Agents.Core;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.IdentityModel.Validators;

namespace TeamsSupport.Agent;

/// <summary>
/// JWT bearer authentication for channel requests to the bot, accepting Bot Framework
/// tokens and Entra tokens from the configured tenant for the bot's client ID.
/// </summary>
public static class AgentAuthentication
{
    private const string BearerPrefix = "Bearer ";

    private static readonly ConcurrentDictionary<
        string, ConfigurationManager<OpenIdConnectConfiguration>> Metadata = [];

    /// <summary>Registers JWT bearer as the default scheme with Bot Framework and tenant-bound Entra validation.</summary>
    public static void AddAgentAspNetAuthentication(
        this IServiceCollection services,
        string clientId,
        string tenantId)
    {
        services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme =
                JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme =
                JwtBearerDefaults.AuthenticationScheme;
        }).AddJwtBearer(options =>
        {
            options.SaveToken = true;
            options.TokenValidationParameters = CreateTokenValidationParameters(clientId, tenantId);
            options.TokenValidationParameters
                .EnableAadSigningKeyIssuerValidation();
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = SelectSigningKeyMetadata,
                OnTokenValidated = RejectTenantIssuerMismatch,
            };
        });
    }

    /// <summary>Requires a signed, unexpired token for the bot's client ID from Bot Framework or the tenant's Entra issuers.</summary>
    private static TokenValidationParameters CreateTokenValidationParameters(
        string clientId, string tenantId) => new()
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromMinutes(5),
        ValidIssuers =
        [
            AuthenticationConstants.BotFrameworkTokenIssuer,
            $"https://sts.windows.net/{tenantId}/",
            $"https://login.microsoftonline.com/{tenantId}/v2.0",
        ],
        ValidAudiences = [clientId],
        ValidateIssuerSigningKey = true,
        RequireSignedTokens = true,
    };

    /// <summary>
    /// Points signing-key discovery at the Bot Framework metadata for Bot Framework tokens
    /// and at the public Entra metadata otherwise; managers are cached per metadata URL.
    /// </summary>
    private static Task SelectSigningKeyMetadata(MessageReceivedContext context)
    {
        var metadataUrl = MetadataUrlFor(context.Request.Headers.Authorization.ToString());
        context.Options.TokenValidationParameters.ConfigurationManager =
            Metadata.GetOrAdd(metadataUrl, url =>
                new ConfigurationManager<OpenIdConnectConfiguration>(
                    url,
                    new OpenIdConnectConfigurationRetriever(),
                    new HttpClient()));
        return Task.CompletedTask;
    }

    /// <summary>
    /// Peeks at the unvalidated issuer only to choose key metadata; malformed tokens use the
    /// default and are rejected later by full validation.
    /// </summary>
    private static string MetadataUrlFor(string authorization)
    {
        if (!authorization.StartsWith(BearerPrefix, StringComparison.Ordinal) ||
            authorization.Length <= BearerPrefix.Length)
        {
            return AuthenticationConstants.PublicOpenIdMetadataUrl;
        }
        try
        {
            var token = new JsonWebToken(authorization[BearerPrefix.Length..]);
            return token.Issuer.Equals(
                    AuthenticationConstants.BotFrameworkTokenIssuer,
                    StringComparison.OrdinalIgnoreCase)
                ? AuthenticationConstants.PublicAzureBotServiceOpenIdMetadataUrl
                : AuthenticationConstants.PublicOpenIdMetadataUrl;
        }
        catch (ArgumentException)
        {
            return AuthenticationConstants.PublicOpenIdMetadataUrl;
        }
    }

    /// <summary>Fails non-Bot Framework tokens whose tenant ID claim does not match their issuer.</summary>
    private static Task RejectTenantIssuerMismatch(TokenValidatedContext context)
    {
        var issuer =
            context.Principal?.FindFirst("iss")?.Value;
        if (!string.Equals(
                issuer,
                AuthenticationConstants.BotFrameworkTokenIssuer,
                StringComparison.OrdinalIgnoreCase) &&
            context.Principal?.Identity is ClaimsIdentity identity &&
            !identity.IsTenantIdIssuerValid())
        {
            context.Fail(
                "Token tenant ID does not match its issuer.");
        }
        return Task.CompletedTask;
    }
}
