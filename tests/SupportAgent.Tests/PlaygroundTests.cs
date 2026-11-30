using Microsoft.Agents.Core.Models;
using Microsoft.Extensions.Configuration;
using TeamsSupport.Agent;

namespace SupportAgent.Tests;

public sealed class PlaygroundTests
{
    [Fact]
    public void PlaygroundCannotBeEnabledOutsideLocalMode()
    {
        Assert.Throws<InvalidOperationException>(() =>
            PlaygroundSettings.Load(Configuration(), local: false));
    }

    [Theory]
    [InlineData("https://127.0.0.1:56150/_connector", 8089)]
    [InlineData("http://localhost:56150/_connector", 8089)]
    [InlineData("http://example.com:56150/_connector", 8089)]
    [InlineData("http://127.0.0.1:56150/_connector?redirect=true", 8089)]
    [InlineData("http://127.0.0.1:56150/_connector", 8088)]
    [InlineData("http://127.0.0.1:56150/_connector", 56150)]
    public void PlaygroundRejectsNonIsolatedEndpoints(string serviceUrl, int port)
    {
        Assert.Throws<InvalidOperationException>(() =>
            PlaygroundSettings.Load(Configuration(serviceUrl, port), local: true));
    }

    [Fact]
    public void LoopbackConnectorRequiresExplicitPlaygroundConfiguration()
    {
        var activity = Message("http://127.0.0.1:56150/_connector");
        var settings = PlaygroundSettings.Load(Configuration(), local: true)!;

        Assert.Throws<InvalidDataException>(() =>
            ChannelValidation.Validate(activity, "test-tenant"));
        Assert.Equal("test-user", ChannelValidation.Validate(
            activity, "test-tenant", playgroundServiceUrl: settings.ServiceUrl));
    }

    [Theory]
    [InlineData("http://127.0.0.1:56151/_connector", "test-tenant", "test-user")]
    [InlineData("http://127.0.0.1:56150/other", "test-tenant", "test-user")]
    [InlineData("http://127.0.0.1:56150/_connector", "other-tenant", "test-user")]
    [InlineData("http://127.0.0.1:56150/_connector", "test-tenant", null)]
    public void PlaygroundPreservesConnectorTenantAndUserValidation(
        string serviceUrl, string tenantId, string? userId)
    {
        var activity = Message(serviceUrl);
        activity.From.AadObjectId = userId;
        var settings = PlaygroundSettings.Load(Configuration(), local: true)!;

        Assert.Throws<InvalidDataException>(() => ChannelValidation.Validate(
            activity, tenantId, playgroundServiceUrl: settings.ServiceUrl));
    }

    private static Activity Message(string serviceUrl) => new()
    {
        ChannelId = Channels.Msteams,
        ServiceUrl = serviceUrl,
        From = new ChannelAccount { AadObjectId = "test-user" },
        Conversation = new ConversationAccount
        {
            Id = "test-conversation",
            ConversationType = "personal",
            TenantId = "test-tenant",
        },
    };

    private static IConfiguration Configuration(
        string serviceUrl = "http://127.0.0.1:56150/_connector", int port = 8089) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Playground:Enabled"] = "true",
                ["Playground:Port"] = port.ToString(),
                ["Playground:ServiceUrl"] = serviceUrl,
            }).Build();
}
