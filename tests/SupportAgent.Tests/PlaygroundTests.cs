using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Core.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TeamsSupport.Agent;

namespace SupportAgent.Tests;

[Collection("Agent hosting environment")]
public sealed class PlaygroundTests : IDisposable
{
    private readonly Dictionary<string, string?> _originalEnvironment = [];
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private const string User = "f8888888-8888-4888-8888-888888888888";

    [Theory]
    [InlineData("127.0.0.1", "localhost:8088", null, null, true)]
    [InlineData("::1", "[::1]:8088", "http://localhost:56150", null, true)]
    [InlineData("192.0.2.1", "localhost:8088", null, null, false)]
    [InlineData("127.0.0.1", "tunnel.example", null, null, false)]
    [InlineData("127.0.0.1", "localhost:8088", "https://external.example", null, false)]
    [InlineData("127.0.0.1", "localhost:8088", null, "X-Forwarded-For", false)]
    [InlineData("127.0.0.1", "localhost:8088", null, "Forwarded", false)]
    public void LocalTransportRejectsRemoteAndForwardedRequests(
        string remote, string host, string? origin, string? forwarded, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        context.Request.Host = new HostString(host);
        if (origin is not null) context.Request.Headers.Origin = origin;
        if (forwarded is not null) context.Request.Headers[forwarded] = "192.0.2.1";

        Assert.Equal(expected, PlaygroundEndpoints.IsLocalRequest(context.Request));
    }

    [Theory]
    [InlineData("Production", "1")]
    [InlineData("Development", "0")]
    public void SimulationCannotBeEnabledOutsideLocalDevelopment(string environment, string local)
    {
        using var factory = Factory(environment: environment, local: local);
        Assert.Throws<OptionsValidationException>(() => factory.CreateClient());
    }

    [Fact]
    public async Task DisabledSimulationHasNoRouteEvenWithSpoofedHeaders()
    {
        using var factory = Factory(enabled: false);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/playground/messages")
        {
            Content = Message(),
        };
        request.Headers.Add("x-agent-session-id", "spoofed");
        request.Headers.Add("x-playground", "true");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task SimulatedMessagesCannotAssertOtherUsersTenantsOrConnectorUrls()
    {
        var agent = new ProbeAgent();
        using var factory = Factory(agent);
        using var client = factory.CreateClient();

        foreach (var conversation in new[] { "first", "second", "first" })
        {
            using var response = await client.PostAsync("/playground/messages", Message(conversation));
            response.EnsureSuccessStatusCode();
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            Assert.Equal("local reply", document.RootElement.GetProperty("activities")[0]
                .GetProperty("text").GetString());
        }

        Assert.Equal(["playground:first", "playground:second", "playground:first"],
            agent.Activities.Select(activity => activity.Conversation.Id));
        Assert.All(agent.Activities, activity =>
        {
            Assert.Equal(Channels.Msteams, activity.ChannelId);
            Assert.Equal(User, activity.From.AadObjectId);
            Assert.Equal(User, ChannelValidation.Validate(activity, Tenant));
            Assert.Equal("https://smba.trafficmanager.net/playground/", activity.ServiceUrl);
            Assert.Equal("personal", activity.Conversation.ConversationType);
        });
    }

    [Fact]
    public async Task RealAgentRepliesThroughTheLocalSdkTransport()
    {
        using var factory = Factory();
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/playground/messages", new
        {
            type = "message",
            id = "image-message",
            conversation = new { id = "local" },
            deliveryMode = "expectReplies",
            attachments = new[] { new { contentType = "image/png" } },
        });

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Screenshots are supported only through the secure sharing companion.", body);
        Assert.DoesNotContain("signed-in users", body);
    }

    [Theory]
    [InlineData("/api/messages")]
    [InlineData("/activity/messages")]
    public async Task EnablingSimulationDoesNotRemoveChannelAuthentication(string path)
    {
        using var factory = Factory();
        using var client = factory.CreateClient();

        using var response = await client.PostAsync(path, Message());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("invoke", "expectReplies")]
    [InlineData("message", "default")]
    public async Task UnsupportedActivityTransportsAreRejected(string type, string deliveryMode)
    {
        var agent = new ProbeAgent();
        using var factory = Factory(agent);
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/playground/messages", new
        {
            type, deliveryMode, id = "message", conversation = new { id = "local" },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(agent.Activities);
    }

    [Fact]
    public async Task DelegatedSignInCannotRunWithTheSimulatedIdentity()
    {
        var agent = new ProbeAgent();
        using var factory = Factory(agent);
        using var client = factory.CreateClient();
        using var response = await client.PostAsync("/playground/messages", Message(text: "/me"));

        response.EnsureSuccessStatusCode();
        Assert.Contains("must be tested in Teams", await response.Content.ReadAsStringAsync());
        Assert.Empty(agent.Activities);
    }

    [Theory]
    [InlineData("installationUpdate")]
    [InlineData("conversationUpdate")]
    public async Task PlaygroundStartupEventsDoNotCreateAgentWork(string type)
    {
        var agent = new ProbeAgent();
        using var factory = Factory(agent);
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/playground/messages", new { type });

        response.EnsureSuccessStatusCode();
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.Empty(document.RootElement.GetProperty("activities").EnumerateArray());
        Assert.Empty(agent.Activities);
    }

    private static JsonContent Message(string conversation = "local", string text = "/share") =>
        JsonContent.Create(new
        {
            type = "message",
            id = Guid.NewGuid().ToString(),
            text,
            deliveryMode = "expectReplies",
            channelId = "emulator",
            serviceUrl = "https://attacker.example",
            from = new { id = "forged", aadObjectId = "forged-user" },
            channelData = new { tenant = new { id = "forged-tenant" } },
            conversation = new { id = conversation, conversationType = "groupChat" },
        });

    private WebApplicationFactory<Program> Factory(
        IAgent? agent = null, bool enabled = true, string environment = "Development", string local = "1")
    {
        var settings = new Dictionary<string, string?>
        {
            ["Playground__Enabled"] = enabled.ToString(),
            ["Playground__UserId"] = User,
            ["SUPPORT_LOCAL"] = local,
            ["DOTNET_ENVIRONMENT"] = environment,
            ["ASPNETCORE_ENVIRONMENT"] = environment,
            ["TENANT_ID"] = Tenant,
            ["API_CLIENT_ID"] = "22222222-2222-2222-2222-222222222222",
            ["LOCAL_SERVICE_TOKEN"] = new string('x', 64),
            ["BROKER_URL"] = local == "1" ? "http://localhost:3000" : "https://localhost",
            ["MODEL_ENDPOINT"] = "https://localhost/",
            ["PUBLIC_URL"] = "https://localhost",
            ["FOUNDRY_AGENT_SESSION_ID"] = null,
            ["Connections__ServiceConnection__Settings__ClientId"] =
                "33333333-3333-3333-3333-333333333333",
            ["Connections__ServiceConnection__Settings__AuthType"] =
                local == "1" ? "ClientSecret" : "IdentityProxyManager",
            ["Connections__ServiceConnection__Settings__ClientSecret"] = "local-test-only",
            ["Connections__ServiceConnection__Settings__AuthorityEndpoint"] =
                $"https://login.microsoftonline.com/{Tenant}",
        };
        foreach (var (key, value) in settings)
        {
            _originalEnvironment.TryAdd(key, Environment.GetEnvironmentVariable(key));
            Environment.SetEnvironmentVariable(key, value);
        }
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter, LoopbackRequestFilter>();
                if (agent is not null) services.AddSingleton(agent);
            });
        });
    }

    public void Dispose()
    {
        foreach (var (key, value) in _originalEnvironment)
        {
            Environment.SetEnvironmentVariable(key, value);
        }
    }

    private sealed class LoopbackRequestFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Loopback;
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    [CollectionDefinition("Agent hosting environment", DisableParallelization = true)]
    public sealed class AgentHostingEnvironmentCollection;

    private sealed class ProbeAgent : IAgent
    {
        public List<IActivity> Activities { get; } = [];

        public async Task OnTurnAsync(ITurnContext context, CancellationToken cancellationToken)
        {
            Activities.Add(context.Activity);
            await context.SendActivityAsync("local reply", cancellationToken: cancellationToken);
        }
    }
}
