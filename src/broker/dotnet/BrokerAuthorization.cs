using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.Extensions.Options;

namespace TeamsSupport.Web;

/// <summary>Authorization policy names for the broker's route groups.</summary>
public static class BrokerPolicies
{
    /// <summary>Signed-in users of the configured tenant acting on their own session (<c>/api</c>).</summary>
    public const string CompanionUser = "CompanionUser";

    /// <summary>Allow-listed service principals of the configured tenant (<c>/internal</c>).</summary>
    public const string ServiceCaller = "ServiceCaller";
}

/// <summary>Requires a delegated user of the configured tenant; service principals are refused.</summary>
public sealed class CompanionUserRequirement : IAuthorizationRequirement;

/// <summary>Requires an allow-listed service principal (or developer CLI user) of the configured tenant.</summary>
public sealed class ServiceCallerRequirement : IAuthorizationRequirement;

/// <summary>Evaluates <see cref="CompanionUserRequirement"/>.</summary>
public sealed class CompanionUserHandler(IOptions<BrokerAuthOptions> options)
    : AuthorizationHandler<CompanionUserRequirement>
{
    /// <inheritdoc />
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context, CompanionUserRequirement requirement)
    {
        if (IsCompanionUser(context.User, options.Value))
        {
            context.Succeed(requirement);
        }
        return Task.CompletedTask;
    }

    /// <summary>A user (not an app) with a valid object ID in the configured tenant.</summary>
    public static bool IsCompanionUser(ClaimsPrincipal user, BrokerAuthOptions settings) =>
        user.TenantId() == settings.TenantId &&
        Guid.TryParse(user.ObjectId(), out _) &&
        !user.IsAppOnly() &&
        !settings.ServicePrincipalIds.Contains(user.ObjectId());
}

/// <summary>Evaluates <see cref="ServiceCallerRequirement"/>.</summary>
public sealed class ServiceCallerHandler(IOptions<BrokerAuthOptions> options)
    : AuthorizationHandler<ServiceCallerRequirement>
{
    /// <summary>The Azure CLI's public client ID, used by developers calling internal routes.</summary>
    public const string AzureCliClientId = "04b07795-8ddb-461a-bbee-02f9e1bf7b46";

    /// <inheritdoc />
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context, ServiceCallerRequirement requirement)
    {
        var settings = options.Value;
        if (context.User.TenantId() == settings.TenantId &&
            (IsAllowedService(context.User, settings) || IsDeveloperCliUser(context.User, settings)))
        {
            context.Succeed(requirement);
        }
        return Task.CompletedTask;
    }

    /// <summary>An app-only token from an allow-listed principal; the orchestrator must also match its client ID when configured.</summary>
    private static bool IsAllowedService(ClaimsPrincipal user, BrokerAuthOptions settings) =>
        user.IsAppOnly() &&
        settings.ServicePrincipalIds.Contains(user.ObjectId()) &&
        (user.ObjectId() != settings.AgentPrincipalId ||
         string.IsNullOrEmpty(settings.AgentClientId) ||
         string.Equals(user.ClientAppId(), settings.AgentClientId, StringComparison.OrdinalIgnoreCase));

    /// <summary>A delegated Azure CLI token for an allow-listed developer with the API's user scope.</summary>
    private static bool IsDeveloperCliUser(ClaimsPrincipal user, BrokerAuthOptions settings) =>
        !user.IsAppOnly() &&
        settings.DevServiceUserIdSet.Contains(user.ObjectId()) &&
        string.Equals(user.ClientAppId(), AzureCliClientId, StringComparison.OrdinalIgnoreCase) &&
        user.HasScope("access_as_user");
}

/// <summary>
/// Writes broker authorization failures as JSON: 401 <c>unauthorized</c> when no identity was
/// presented and 403 <c>forbidden</c> when the identity may not use the route.
/// </summary>
public sealed class JsonAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
{
    /// <inheritdoc />
    public async Task HandleAsync(
        RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Challenged)
        {
            await WriteAsync(context, new ApiException(401, "unauthorized", "Sign in to continue."));
        }
        else if (authorizeResult.Forbidden)
        {
            await WriteAsync(context, new ApiException(403, "forbidden", "This caller may not use this route."));
        }
        else
        {
            await next(context);
        }
    }

    /// <summary>Logs and writes the rejection.</summary>
    private static Task WriteAsync(HttpContext context, ApiException rejection)
    {
        context.RequestServices.GetRequiredService<ILogger<JsonAuthorizationResultHandler>>().LogInformation(
            "request_rejected method={Method} path={Path} status={Status} code={Code}",
            context.Request.Method, context.Request.Path, rejection.StatusCode, rejection.Code);
        return ApiErrors.WriteAsync(context, rejection.StatusCode, rejection.Code, rejection.Message);
    }
}

/// <summary>Registers broker authentication schemes and route policies.</summary>
public static class BrokerAuthenticationExtensions
{
    /// <summary>
    /// Adds Easy Auth and local development schemes, the companion and service policies, and
    /// JSON 401/403 responses. Options are bound from root configuration and validated at startup.
    /// </summary>
    public static IServiceCollection AddBrokerAuthentication(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<BrokerAuthOptions>()
            .Bind(configuration)
            .PostConfigure<IHostEnvironment>((options, environment) =>
                options.DevelopmentEnvironment = environment.IsDevelopment())
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<BrokerAuthOptions>, BrokerAuthOptionsValidator>();
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, EasyAuthHandler>(EasyAuthHandler.SchemeName, null)
            .AddScheme<AuthenticationSchemeOptions, LocalServiceAuthHandler>(LocalServiceAuthHandler.SchemeName, null)
            .AddScheme<AuthenticationSchemeOptions, LocalUserAuthHandler>(LocalUserAuthHandler.SchemeName, null);
        services.AddSingleton<IAuthorizationHandler, CompanionUserHandler>();
        services.AddSingleton<IAuthorizationHandler, ServiceCallerHandler>();
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, JsonAuthorizationResultHandler>();
        services.AddAuthorizationBuilder()
            .AddPolicy(BrokerPolicies.CompanionUser, policy => policy
                .AddAuthenticationSchemes(EasyAuthHandler.SchemeName, LocalUserAuthHandler.SchemeName)
                .RequireAuthenticatedUser()
                .AddRequirements(new CompanionUserRequirement()))
            .AddPolicy(BrokerPolicies.ServiceCaller, policy => policy
                .AddAuthenticationSchemes(EasyAuthHandler.SchemeName, LocalServiceAuthHandler.SchemeName)
                .RequireAuthenticatedUser()
                .AddRequirements(new ServiceCallerRequirement()));
        return services;
    }
}
