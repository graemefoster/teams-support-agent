using System.Net;
using System.Security.Claims;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Hosting.AspNetCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using TeamsSupport.Agent;

namespace SupportAgent.Tests;

[Collection("Agent hosting environment")]
public sealed class AgentHostingTests : IDisposable
{
    private readonly Dictionary<string, string?> _originalEnvironment = [];
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public AgentHostingTests()
    {
        var environment = new Dictionary<string, string?>
        {
            ["SUPPORT_LOCAL"] = "0",
            ["LOCAL_SERVICE_TOKEN"] = null,
            ["Connections__ServiceConnection__Settings__FederatedTokenFile"] = null,
            ["FOUNDRY_AGENT_SESSION_ID"] = null,
            ["TENANT_ID"] = "11111111-1111-1111-1111-111111111111",
            ["API_CLIENT_ID"] = "22222222-2222-2222-2222-222222222222",
            ["Connections__ServiceConnection__Settings__ClientId"] =
                "33333333-3333-3333-3333-333333333333",
            ["Connections__ServiceConnection__Settings__AuthorityEndpoint"] =
                "https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111",
            ["Connections__ServiceConnection__Settings__AuthType"] =
                "IdentityProxyManager",
            ["BROKER_URL"] = "https://localhost",
            ["MODEL_ENDPOINT"] = "https://localhost/",
            ["PUBLIC_URL"] = "https://localhost",
        };
        foreach (var (key, value) in environment)
        {
            _originalEnvironment[key] = Environment.GetEnvironmentVariable(key);
            Environment.SetEnvironmentVariable(key, value);
        }
        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseEnvironment("Production"));
        _client = _factory.CreateClient();
    }

    [Theory]
    [InlineData("/api/messages")]
    [InlineData("/activity/messages")]
    public async Task LocalWorkloadIdentityRoutesRequireAuthentication(string path)
    {
        Environment.SetEnvironmentVariable("SUPPORT_LOCAL", "1");
        Environment.SetEnvironmentVariable("LOCAL_SERVICE_TOKEN", new string('x', 64));
        Environment.SetEnvironmentVariable("BROKER_URL", "http://127.0.0.1:3000");
        Environment.SetEnvironmentVariable(
            "Connections__ServiceConnection__Settings__AuthType", "WorkloadIdentity");
        Environment.SetEnvironmentVariable(
            "Connections__ServiceConnection__Settings__FederatedTokenFile", "/tmp/test-assertion");
        using var factory = _factory.WithWebHostBuilder(_ => { });
        using var client = factory.CreateClient();
        using var response = await client.PostAsync(path,
            System.Net.Http.Json.JsonContent.Create(new { type = "message", text = "/me" }));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("/activity/messages")]
    [InlineData("/api/messages")]
    public async Task ActivityRoutesExistAndRequireAuthentication(string path)
    {
        using var content = new StringContent(
            """{"type":"message","text":"/share"}""",
            System.Text.Encoding.UTF8, "application/json");
        using var response = await _client.PostAsync(path, content);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(response.Headers.WwwAuthenticate,
            challenge => challenge.Scheme == "Bearer");
    }

    [Theory]
    [InlineData("/activity/messages", "signin/tokenExchange")]
    [InlineData("/activity/messages", "signin/verifyState")]
    [InlineData("/api/messages", "signin/tokenExchange")]
    [InlineData("/api/messages", "signin/verifyState")]
    public async Task AnonymousSigninCallbacksRequireAuthentication(string path, string name)
    {
        using var content = System.Net.Http.Json.JsonContent.Create(new
        {
            type = "invoke",
            name,
            channelId = "msteams",
            serviceUrl = "https://smba.trafficmanager.net/amer/",
            from = new { id = "teams-user", aadObjectId = "user" },
            conversation = new
            {
                id = "conversation",
                conversationType = "personal",
                tenantId = "11111111-1111-1111-1111-111111111111",
            },
            value = new { id = "exchange", connectionName = "TeamsSso", token = "untrusted" },
        });

        using var response = await _client.PostAsync(path, content);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(response.Headers.WwwAuthenticate,
            challenge => challenge.Scheme == "Bearer");
    }

    [Theory]
    [InlineData("/readiness")]
    [InlineData("/liveness")]
    [InlineData("/healthz")]
    public async Task HealthProbesAreAvailableWithoutAuthentication(string path)
    {
        using var response = await _client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("image/png", "data:image/png;base64,c3ludGhldGlj")]
    [InlineData("image/jpeg", "https://smba.trafficmanager.net/v3/attachments/image/views/original")]
    [InlineData("application/vnd.microsoft.teams.file.download.info", null)]
    public async Task TeamsImageAttachmentsDirectUsersToTheBackChannel(
        string contentType, string? contentUrl)
    {
        var agent = _factory.Services.GetRequiredService<IAgent>();
        var adapter = (IChannelAdapter)_factory.Services.GetRequiredService<IAgentHttpAdapter>();
        using var context = new TurnContext(adapter, new Activity
        {
            Type = ActivityTypes.Message,
            Id = "attachment-test",
            ChannelId = Channels.Msteams,
            ServiceUrl = "https://smba.trafficmanager.net/amer/",
            From = new ChannelAccount { Id = "teams-user", AadObjectId = "user" },
            Recipient = new ChannelAccount { Id = "support-agent" },
            Conversation = new ConversationAccount
            {
                Id = "conversation",
                ConversationType = "personal",
                TenantId = "11111111-1111-1111-1111-111111111111",
            },
            Attachments = [new Attachment { ContentType = contentType, ContentUrl = contentUrl }],
        });
        var replies = new List<IActivity>();
        context.OnSendActivities((_, activities, _) =>
        {
            replies.AddRange(activities);
            return Task.FromResult(activities.Select(_ => new ResourceResponse("reply")).ToArray());
        });

        await agent.OnTurnAsync(context, CancellationToken.None);

        var reply = Assert.Single(replies, activity => activity.Type == ActivityTypes.Message);
        Assert.Contains("Screenshots are supported only through the secure sharing companion.", reply.Text);
        Assert.Contains("/analyze", reply.Text);
        Assert.Empty(reply.Attachments ?? []);
    }

    [Fact]
    public async Task FoundryGatewayActivityUsesTheConfiguredOutboundIdentity()
    {
        Environment.SetEnvironmentVariable("FOUNDRY_AGENT_SESSION_ID", "test-session");
        var adapter = new RecordingAdapter();
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
                services.AddSingleton<IAgentHttpAdapter>(adapter)));
        using var client = factory.CreateClient();
        using var content = new StringContent(
            """{"type":"message","text":"/share"}""",
            System.Text.Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/activity/messages", content);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.IsType<ScreenSupportAgent>(adapter.Agent);
        Assert.True(adapter.User?.Identity?.IsAuthenticated);
        Assert.Equal("33333333-3333-3333-3333-333333333333",
            adapter.User?.FindFirst("appid")?.Value);
        Assert.Equal("33333333-3333-3333-3333-333333333333",
            adapter.User?.FindFirst("aud")?.Value);

        using var directResponse = await client.PostAsync("/api/messages", content);
        Assert.Equal(HttpStatusCode.Unauthorized, directResponse.StatusCode);
        Assert.Equal(1, adapter.Calls);
    }

    [Fact]
    public async Task CallerHeadersCannotEnableFoundryGatewayTrust()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/activity/messages");
        request.Headers.Add("x-agent-session-id", "spoofed-session");
        request.Headers.Add("x-agent-user-id", "spoofed-user");
        request.Headers.Add("x-agent-foundry-call-id", "spoofed-call");
        request.Content = new StringContent(
            """{"type":"message","text":"/share"}""",
            System.Text.Encoding.UTF8, "application/json");

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        foreach (var (key, value) in _originalEnvironment)
        {
            Environment.SetEnvironmentVariable(key, value);
        }
    }

    private sealed class RecordingAdapter : IAgentHttpAdapter
    {
        public IAgent? Agent { get; private set; }
        public ClaimsPrincipal? User { get; private set; }
        public int Calls { get; private set; }

        public Task ProcessAsync(
            HttpRequest request,
            HttpResponse response,
            IAgent agent,
            CancellationToken cancellationToken = default)
        {
            Agent = agent;
            User = request.HttpContext.User;
            Calls++;
            response.StatusCode = StatusCodes.Status202Accepted;
            return Task.CompletedTask;
        }
    }
}
