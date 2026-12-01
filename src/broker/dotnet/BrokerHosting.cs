using System.Text.Json.Serialization;
using Azure.Data.Tables;
using Azure.Identity;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Options;

namespace TeamsSupport.Web;

/// <summary>Host-level settings bound from the existing App Service setting names.</summary>
public sealed class BrokerHostOptions
{
    /// <summary>Public HTTPS origin of the broker and companion page.</summary>
    [ConfigurationKeyName("PUBLIC_URL")]
    public string? PublicUrl { get; set; }

    /// <summary>Optional folder holding the built companion SPA.</summary>
    [ConfigurationKeyName("WEB_DIST")]
    public string? WebDist { get; set; }

    /// <summary>Azure Table name for sessions.</summary>
    [ConfigurationKeyName("TABLE_NAME")]
    public string TableName { get; set; } = "SupportSessions";

    /// <summary>Azure Table service endpoint; required outside local mode.</summary>
    [ConfigurationKeyName("STORAGE_ACCOUNT_URL")]
    public string? StorageAccountUrl { get; set; }
}

/// <summary>Service registration and pipeline wiring for the broker.</summary>
public static class BrokerHosting
{
    /// <summary>Largest request body Kestrel accepts.</summary>
    public const int MaxRequestBytes = RequestValidation.MaxFrameBytes;

    /// <summary>
    /// Registers the broker API: JSON conventions, authentication and policies, error handling,
    /// companion options, the <see cref="Broker"/> and its MCP capture tool. Session and screenshot
    /// stores are registered separately (see <see cref="AddBrokerStorage"/>).
    /// </summary>
    public static IServiceCollection AddBrokerApi(this IServiceCollection services, IConfiguration configuration)
    {
        services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull);
        services.AddBrokerAuthentication(configuration);
        services.AddExceptionHandler<ApiExceptionHandler>();
        services.AddProblemDetails();
        services.AddOptions<BrokerHostOptions>().Bind(configuration);
        services.AddOptions<CompanionOptions>()
            .BindConfiguration(CompanionOptions.Section)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(CreateBroker);
        services.AddMcpServer(options =>
            options.ServerInfo = new() { Name = "TeamsSupportBrokerMcp", Version = "1.0.0" })
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools<ScreenCaptureMcpTools>();
        return services;
    }

    /// <summary>
    /// Registers Azure Table sessions and Blob screenshots: Azurite in local mode
    /// (<c>SUPPORT_LOCAL=1</c>), otherwise the managed identity against the configured accounts.
    /// </summary>
    public static IServiceCollection AddBrokerStorage(this IServiceCollection services, IConfiguration configuration)
    {
        var local = configuration["SUPPORT_LOCAL"] == "1";
        var developmentConnection = configuration["Storage:DevelopmentConnectionString"];
        services.AddOptions<BrokerHostOptions>()
            .Validate(options => local || IsHttpsServiceUri(options.StorageAccountUrl),
                "STORAGE_ACCOUNT_URL must be an HTTPS Table service URI.")
            .ValidateOnStart();
        services.AddScreenshotOptions(local);
        services.AddSingleton(provider => CreateTableClient(
            provider.GetRequiredService<IOptions<BrokerHostOptions>>().Value, local, developmentConnection));
        services.AddSingleton(provider => CreateScreenshotContainer(
            provider.GetRequiredService<IOptions<ScreenshotOptions>>().Value, local, developmentConnection));
        services.AddSingleton<ISessionStore>(provider => new AzureTableSessionStore(
            provider.GetRequiredService<TableClient>(),
            provider.GetRequiredService<IOptions<BrokerAuthOptions>>().Value.TenantId));
        services.AddSingleton<IScreenshotStore, BlobScreenshotStore>();
        services.AddHostedService<ScreenshotCleanupService>();
        return services;
    }

    /// <summary>
    /// Creates Azurite tables and containers in local mode, then recovers persisted sessions
    /// (sharing stops and interrupted commands are canceled after a restart).
    /// </summary>
    public static async Task InitializeBrokerStateAsync(this WebApplication app)
    {
        if (app.Configuration["SUPPORT_LOCAL"] == "1")
        {
            await app.Services.GetRequiredService<TableClient>().CreateIfNotExistsAsync();
            await app.Services.GetRequiredService<BlobContainerClient>().CreateIfNotExistsAsync();
        }
        await app.Services.GetRequiredService<Broker>().RecoverAsync();
    }

    /// <summary>Adds error handling, origin checks and authentication/authorization middleware.</summary>
    public static WebApplication UseBrokerApi(this WebApplication app)
    {
        app.UseExceptionHandler();
        app.UseMiddleware<OriginPolicyMiddleware>();
        app.UseAuthentication();
        app.UseAuthorization();
        return app;
    }

    /// <summary>Maps the health probe, the companion API and the internal API.</summary>
    public static WebApplication MapBrokerApi(this WebApplication app)
    {
        app.MapGet("/healthz", () => Results.Json(new { status = "ok" }));
        app.MapCompanionApi();
        app.MapInternalApi();
        return app;
    }

    /// <summary>Creates the broker from the registered stores and tenant.</summary>
    private static Broker CreateBroker(IServiceProvider provider) =>
        new(provider.GetRequiredService<ISessionStore>(),
            provider.GetRequiredService<IOptions<BrokerAuthOptions>>().Value.TenantId,
            provider.GetRequiredService<IScreenshotStore>(),
            logger: provider.GetRequiredService<ILogger<Broker>>());

    /// <summary>Binds and validates screenshot retention and the Blob service URI.</summary>
    private static void AddScreenshotOptions(this IServiceCollection services, bool local) =>
        services.AddOptions<ScreenshotOptions>()
            .BindConfiguration("Screenshots")
            .ValidateDataAnnotations()
            .Validate(options => options.Retention > TimeSpan.Zero &&
                options.Retention <= TimeSpan.FromMinutes(5),
                "Screenshot retention must be positive and no longer than five minutes.")
            .Validate(options => options.SweepInterval > TimeSpan.Zero &&
                options.SweepInterval <= TimeSpan.FromMinutes(1),
                "Screenshot sweep interval must be positive and no longer than one minute.")
            .Validate(options => local || IsHttpsServiceUri(options.ServiceUri),
                "Screenshots:ServiceUri must be an HTTPS Blob service URI without credentials.")
            .ValidateOnStart();

    /// <summary>An absolute HTTPS URI without query or user info.</summary>
    private static bool IsHttpsServiceUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.Query) &&
        string.IsNullOrEmpty(uri.UserInfo);

    /// <summary>Connects to the session table with Azurite locally or the managed identity in Azure.</summary>
    private static TableClient CreateTableClient(
        BrokerHostOptions options, bool local, string? developmentConnection) =>
        local
            ? new TableClient(developmentConnection, options.TableName)
            : new TableClient(new Uri(options.StorageAccountUrl!), options.TableName, new DefaultAzureCredential());

    /// <summary>Connects to the screenshot container with Azurite locally or the managed identity in Azure.</summary>
    private static BlobContainerClient CreateScreenshotContainer(
        ScreenshotOptions options, bool local, string? developmentConnection) =>
        (local
            ? new BlobServiceClient(developmentConnection)
            : new BlobServiceClient(new Uri(options.ServiceUri), new DefaultAzureCredential()))
        .GetBlobContainerClient(options.ContainerName);
}
