using System.Collections.Concurrent;
using Microsoft.Agents.Authentication;
using Microsoft.Agents.Core;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.IdentityModel.Validators;

namespace TeamsSupport.Agent;

public static class AgentAuthentication
{
    private static readonly ConcurrentDictionary<
        string, ConfigurationManager<OpenIdConnectConfiguration>> Metadata = [];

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
            options.TokenValidationParameters = new TokenValidationParameters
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
            options.TokenValidationParameters
                .EnableAadSigningKeyIssuerValidation();
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    var authorization =
                        context.Request.Headers.Authorization.ToString();
                    var metadataUrl =
                        AuthenticationConstants.PublicOpenIdMetadataUrl;
                    if (authorization.StartsWith(
                            "Bearer ", StringComparison.Ordinal) &&
                        authorization.Length > 7)
                    {
                        try
                        {
                            var token = new JsonWebToken(authorization[7..]);
                            if (token.Issuer.Equals(
                                    AuthenticationConstants.BotFrameworkTokenIssuer,
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                metadataUrl =
                                    AuthenticationConstants
                                        .PublicAzureBotServiceOpenIdMetadataUrl;
                            }
                        }
                        catch (ArgumentException)
                        {
                        }
                    }
                    context.Options.TokenValidationParameters.ConfigurationManager =
                        Metadata.GetOrAdd(metadataUrl, url =>
                            new ConfigurationManager<OpenIdConnectConfiguration>(
                                url,
                                new OpenIdConnectConfigurationRetriever(),
                                new HttpClient()));
                    return Task.CompletedTask;
                },
                OnTokenValidated = context =>
                {
                    var issuer =
                        context.Principal?.FindFirst("iss")?.Value;
                    if (!string.Equals(
                            issuer,
                            AuthenticationConstants.BotFrameworkTokenIssuer,
                            StringComparison.OrdinalIgnoreCase) &&
                        context.Principal?.Identity is
                            System.Security.Claims.ClaimsIdentity identity &&
                        !identity.IsTenantIdIssuerValid())
                    {
                        context.Fail(
                            "Token tenant ID does not match its issuer.");
                    }
                    return Task.CompletedTask;
                },
            };
        });
    }
}
