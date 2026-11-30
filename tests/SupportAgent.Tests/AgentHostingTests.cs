using System.Net;
using System.Security.Claims;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Hosting.AspNetCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using TeamsSupport.Agent;

namespace SupportAgent.Tests;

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
            ["FOUNDRY_AGENT_SESSION_ID"] = null,
            ["Playground__Enabled"] = null,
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
    [InlineData("/readiness")]
    [InlineData("/liveness")]
    [InlineData("/healthz")]
    public async Task HealthProbesAreAvailableWithoutAuthentication(string path)
    {
        using var response = await _client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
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

    [Theory]
    [InlineData("Production", false)]
    [InlineData("Development", true)]
    public void PlaygroundRejectsNonDevelopmentOrFoundryHosts(
        string environment, bool foundry)
    {
        ConfigurePlayground();
        Environment.SetEnvironmentVariable(
            "FOUNDRY_AGENT_SESSION_ID", foundry ? "test-session" : null);
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.UseEnvironment(environment));

        Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
    }

    [Theory]
    [InlineData("/api/messages")]
    [InlineData("/activity/messages")]
    public async Task PlaygroundStillRequiresChannelAuthentication(string path)
    {
        ConfigurePlayground();
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.UseEnvironment("Development"));
        using var client = factory.CreateClient();
        using var content = new StringContent(
            """{"type":"message","text":"hello"}""",
            System.Text.Encoding.UTF8, "application/json");

        using var response = await client.PostAsync(path, content);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private void ConfigurePlayground()
    {
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["SUPPORT_LOCAL"] = "1",
            ["LOCAL_SERVICE_TOKEN"] = new('x', 64),
            ["BROKER_URL"] = "http://127.0.0.1:3000",
            ["Connections__ServiceConnection__Settings__AuthType"] = "ClientSecret",
            ["Connections__ServiceConnection__Settings__ClientSecret"] = "test-secret",
            ["Playground__Enabled"] = "true",
        })
        {
            _originalEnvironment.TryAdd(
                key, Environment.GetEnvironmentVariable(key));
            Environment.SetEnvironmentVariable(key, value);
        }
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
