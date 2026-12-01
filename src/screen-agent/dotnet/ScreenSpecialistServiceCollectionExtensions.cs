using System.ClientModel.Primitives;
using Azure.Core;
using Azure.Identity;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Foundry.Hosting;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;

namespace TeamsSupport.ScreenSpecialist;

/// <summary>
/// Service registration for the screen specialist hosted agent.
/// </summary>
public static class ScreenSpecialistServiceCollectionExtensions
{
    /// <summary>
    /// Registers the settings, Azure credential, broker capture client, model chat client,
    /// screen specialist agent and, when configured, a file-system session store.
    /// </summary>
    public static IServiceCollection AddScreenSpecialist(
        this IServiceCollection services,
        ScreenSpecialistSettings settings)
    {
        services.AddSingleton(settings);
        services.AddSingleton(_ => CreateCredential(settings));
        services.AddHttpClient("mcp");
        services.AddSingleton<IScreenCaptureClient>(provider =>
            new ScreenBrokerClient(
                provider.GetRequiredService<IHttpClientFactory>().CreateClient("mcp"),
                provider.GetRequiredService<ScreenSpecialistSettings>(),
                provider.GetRequiredService<TokenCredential>()));
        services.AddSingleton(provider =>
            CreateChatClient(provider.GetRequiredService<TokenCredential>(), settings));
        services.AddSingleton(provider => CreateAgent(provider, settings));
        services.AddSessionStore(settings.SessionStoreDirectory);
        return services;
    }

    /// <summary>
    /// Uses the Azure CLI identity locally and <see cref="DefaultAzureCredential"/> when hosted,
    /// both pinned to the configured tenant.
    /// </summary>
    private static TokenCredential CreateCredential(ScreenSpecialistSettings settings) =>
        settings.Local
            ? new AzureCliCredential(new AzureCliCredentialOptions
            {
                TenantId = settings.TenantId,
            })
            : new DefaultAzureCredential(new DefaultAzureCredentialOptions
            {
                TenantId = settings.TenantId,
            });

    /// <summary>
    /// Creates an OpenTelemetry-instrumented Responses chat client for the model deployment,
    /// authenticated with Entra and with server-side output storage disabled.
    /// </summary>
    private static IChatClient CreateChatClient(TokenCredential credential, ScreenSpecialistSettings settings)
    {
        var openAi = new OpenAIClient(
            new BearerTokenPolicy(credential, "https://cognitiveservices.azure.com/.default"),
            new OpenAIClientOptions { Endpoint = settings.ModelEndpoint });
        return openAi.GetResponsesClient()
            .AsIChatClientWithStoredOutputDisabled(settings.ModelDeployment)
            .AsBuilder()
            .UseOpenTelemetry()
            .Build();
    }

    /// <summary>
    /// Creates the screen specialist around a chat agent whose history store strips captured
    /// screenshots and page text before persistence.
    /// </summary>
    private static AIAgent CreateAgent(IServiceProvider provider, ScreenSpecialistSettings settings)
    {
        var inner = new ChatClientAgent(
            provider.GetRequiredService<IChatClient>(),
            new ChatClientAgentOptions
            {
                Name = "ScreenSpecialist",
                Description = "Inspects authorized screenshots from the user's shared browser tab and answers screen-related follow-ups.",
                ChatHistoryProvider = new InMemoryChatHistoryProvider(new InMemoryChatHistoryProviderOptions
                {
                    StorageInputRequestMessageFilter = ScreenSpecialistAgent.RemoveCapturedContent,
                }),
                ChatOptions = new ChatOptions
                {
                    Instructions = SkillCatalog.BuildInstructions(ScreenSpecialistAgent.Instructions),
                    MaxOutputTokens = 1400,
                },
            });
        return new ScreenSpecialistAgent(
            inner,
            provider.GetRequiredService<IScreenCaptureClient>(),
            provider.GetRequiredService<ILogger<ScreenSpecialistAgent>>(),
            settings.McpEndpoint);
    }

    /// <summary>
    /// Persists agent sessions to the given directory, creating it if needed. Does nothing when
    /// no directory is configured.
    /// </summary>
    private static void AddSessionStore(this IServiceCollection services, string? directory)
    {
        if (directory is null)
        {
            return;
        }

        Directory.CreateDirectory(directory);
        services.AddSingleton<AgentSessionStore>(new FileSystemAgentSessionStore(directory));
    }
}
