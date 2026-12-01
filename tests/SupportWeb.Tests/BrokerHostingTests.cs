using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TeamsSupport.Web;

namespace SupportWeb.Tests;

public sealed class BrokerHostingTests : IAsyncLifetime
{
    private const string RemoteHeader = "X-Test-Remote-Ip";
    private const string OidUri = "http://schemas.microsoft.com/identity/claims/objectidentifier";
    private const string TidUri = "http://schemas.microsoft.com/identity/claims/tenantid";
    private static readonly string LocalToken = new('t', 64);

    private readonly string _tenantId = Guid.NewGuid().ToString();
    private readonly string _userId = Guid.NewGuid().ToString();
    private readonly string _agentPrincipalId = Guid.NewGuid().ToString();
    private readonly string _agentClientId = Guid.NewGuid().ToString();
    private readonly string _gatewayPrincipalId = Guid.NewGuid().ToString();
    private readonly List<WebApplication> _apps = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var app in _apps)
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ClientPrincipalHeaderIsIgnoredWithoutEasyAuth()
    {
        var (client, _) = await StartAsync(easyAuth: false);

        using var response = await client.SendAsync(Get("/api/session", UserPrincipal()));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("unauthorized", (await ReadJsonAsync(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task SignedInUserReadsTheirSessionWithoutTheTranscriptButCannotCallInternalRoutes()
    {
        var (client, broker) = await StartAsync();
        var binding = await BindAsync(broker, _userId, "a private question");

        using var session = await client.SendAsync(Get("/api/session", UserPrincipal()));
        using var internalSession = await client.SendAsync(
            Get($"/internal/sessions/{binding.SessionId}", UserPrincipal()));

        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        var body = await session.Content.ReadAsStringAsync();
        Assert.Contains(binding.SessionId, body);
        Assert.DoesNotContain("events", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("a private question", body);
        Assert.Equal(HttpStatusCode.Forbidden, internalSession.StatusCode);
    }

    [Fact]
    public async Task UserWithoutASessionGetsNotFound()
    {
        var (client, _) = await StartAsync();

        using var response = await client.SendAsync(Get("/api/session", UserPrincipal()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("not_found", (await ReadJsonAsync(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task OrchestratorAppPrincipalCallsInternalRoutesButNotTheCompanionApi()
    {
        var (client, broker) = await StartAsync();
        var binding = await BindAsync(broker, _userId);
        var orchestrator = AppPrincipal(_agentPrincipalId, _agentClientId);

        using var internalSession = await client.SendAsync(
            Get($"/internal/sessions/{binding.SessionId}", orchestrator));
        using var companion = await client.SendAsync(Get("/api/session", orchestrator));

        Assert.Equal(HttpStatusCode.OK, internalSession.StatusCode);
        Assert.True((await ReadJsonAsync(internalSession)).TryGetProperty("events", out _));
        Assert.Equal(HttpStatusCode.Forbidden, companion.StatusCode);
    }

    [Fact]
    public async Task AllowListedGatewayIsAcceptedAndUnknownServicesAreRejected()
    {
        var (client, broker) = await StartAsync();
        var binding = await BindAsync(broker, _userId);
        var path = $"/internal/sessions/{binding.SessionId}";

        using var gateway = await client.SendAsync(Get(path, AppPrincipal(_gatewayPrincipalId, Guid.NewGuid().ToString())));
        using var unknown = await client.SendAsync(Get(path, AppPrincipal(Guid.NewGuid().ToString(), _agentClientId)));
        using var wrongClient = await client.SendAsync(Get(path, AppPrincipal(_agentPrincipalId, Guid.NewGuid().ToString())));

        Assert.Equal(HttpStatusCode.OK, gateway.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, wrongClient.StatusCode);
    }

    [Fact]
    public async Task CallersFromAnotherTenantAreRejected()
    {
        var (client, broker) = await StartAsync();
        var binding = await BindAsync(broker, _userId);
        var otherTenant = Guid.NewGuid().ToString();

        using var user = await client.SendAsync(Get("/api/session", UserPrincipal(tenantId: otherTenant)));
        using var service = await client.SendAsync(Get(
            $"/internal/sessions/{binding.SessionId}",
            AppPrincipal(_agentPrincipalId, _agentClientId, otherTenant)));

        Assert.Equal(HttpStatusCode.Forbidden, user.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, service.StatusCode);
    }

    [Fact]
    public async Task MalformedClientPrincipalIsUnauthorized()
    {
        var (client, _) = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/session");
        request.Headers.Add("X-MS-CLIENT-PRINCIPAL", "not-base64!");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task LocalSimulatedUserIsOnlyAvailableToLoopbackCallersInLocalMode()
    {
        var localUser = Guid.NewGuid().ToString();
        var (local, broker) = await StartAsync(easyAuth: false, localMode: true, localUserId: localUser);
        await BindAsync(broker, localUser);
        var (easyAuth, _) = await StartAsync(easyAuth: true, localMode: true, localUserId: localUser);
        var (hosted, _) = await StartAsync(easyAuth: false, localMode: false, localUserId: localUser);

        using var loopback = await local.SendAsync(Get("/api/session", remote: IPAddress.Loopback));
        using var remote = await local.SendAsync(Get("/api/session", remote: IPAddress.Parse("203.0.113.7")));
        using var behindEasyAuth = await easyAuth.SendAsync(Get("/api/session", remote: IPAddress.Loopback));
        using var notLocal = await hosted.SendAsync(Get("/api/session", remote: IPAddress.Loopback));

        Assert.Equal(HttpStatusCode.OK, loopback.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, remote.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, behindEasyAuth.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, notLocal.StatusCode);
    }

    [Fact]
    public async Task LocalServiceTokenIsOnlyAcceptedFromLoopbackOnInternalRoutes()
    {
        var (client, broker) = await StartAsync(easyAuth: false, localMode: true);
        var binding = await BindAsync(broker, _userId);
        var path = $"/internal/sessions/{binding.SessionId}";

        using var valid = await client.SendAsync(Get(path, remote: IPAddress.Loopback, bearer: LocalToken));
        using var wrong = await client.SendAsync(Get(path, remote: IPAddress.Loopback, bearer: new string('x', 64)));
        using var remote = await client.SendAsync(Get(path, remote: IPAddress.Parse("203.0.113.7"), bearer: LocalToken));
        using var simulatedUser = await client.SendAsync(Get(path, remote: IPAddress.Loopback));

        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, remote.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, simulatedUser.StatusCode);
    }

    [Fact]
    public async Task CaptureRequestPollAnswersAtOnceForAnOutOfDateCompanionAnd204WhenNothingChanges()
    {
        var (client, broker) = await StartAsync();
        await BindAsync(broker, _userId);
        var session = await broker.SessionAsync(new Owner(_tenantId, _userId));

        using var unknown = await client.SendAsync(Get("/api/capture-request", UserPrincipal()));
        using var current = await client.SendAsync(Get(
            $"/api/capture-request?generation={session.Generation}&sharing={session.Sharing.ToString().ToLowerInvariant()}",
            UserPrincipal()));

        Assert.Equal(HttpStatusCode.OK, unknown.StatusCode);
        Assert.Equal(session.Id, (await ReadJsonAsync(unknown)).GetProperty("id").GetString());
        Assert.Equal(HttpStatusCode.NoContent, current.StatusCode);
    }

    [Fact]
    public async Task CompanionPostsRequireXmlHttpRequestHeader()
    {
        var (client, broker) = await StartAsync();
        await BindAsync(broker, _userId);

        using var withoutHeader = await client.SendAsync(Post("/api/sharing", new { sharing = true }, xhr: false));
        using var withHeader = await client.SendAsync(Post("/api/sharing", new { sharing = true }, xhr: true));

        Assert.Equal(HttpStatusCode.Forbidden, withoutHeader.StatusCode);
        Assert.Equal("xhr_required", (await ReadJsonAsync(withoutHeader)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, withHeader.StatusCode);
        Assert.True((await ReadJsonAsync(withHeader)).GetProperty("sharing").GetBoolean());
    }

    [Fact]
    public async Task HealthProbeIsAnonymous()
    {
        var (client, _) = await StartAsync();

        using var response = await client.GetAsync("/healthz");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<(HttpClient Client, Broker Broker)> StartAsync(
        bool easyAuth = true, bool localMode = false, string? localUserId = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TENANT_ID"] = _tenantId,
            ["AGENT_PRINCIPAL_ID"] = _agentPrincipalId,
            ["AGENT_CLIENT_ID"] = _agentClientId,
            ["ADDITIONAL_SERVICE_PRINCIPAL_IDS"] = _gatewayPrincipalId,
            ["DEV_SERVICE_USER_IDS"] = "",
            ["WEBSITE_AUTH_ENABLED"] = easyAuth ? "True" : "",
            ["SUPPORT_LOCAL"] = localMode ? "1" : "0",
            ["LOCAL_SERVICE_TOKEN"] = LocalToken,
            ["LOCAL_USER_ID"] = localUserId ?? BrokerAuthOptions.DefaultLocalUserId,
            ["LOCAL_TENANT_ID"] = "",
            ["PUBLIC_URL"] = "https://support.example",
            ["Companion:CaptureRequestWait"] = "00:00:00.200",
        });
        builder.Services.AddBrokerApi(builder.Configuration);
        builder.Services.AddSingleton<ISessionStore, MemorySessionStore>();
        builder.Services.AddSingleton<IScreenshotStore, MemoryScreenshotStore>();
        var app = builder.Build();
        _apps.Add(app);
        app.Use(SimulateRemoteAddress);
        app.UseBrokerApi();
        app.MapBrokerApi();
        await app.StartAsync();
        return (app.GetTestClient(), app.Services.GetRequiredService<Broker>());
    }

    private static Task SimulateRemoteAddress(HttpContext context, RequestDelegate next)
    {
        if (IPAddress.TryParse(context.Request.Headers[RemoteHeader], out var address))
        {
            context.Connection.RemoteIpAddress = address;
        }
        return next(context);
    }

    private Task<ConversationBinding> BindAsync(Broker broker, string userId, string text = "/share") =>
        broker.BindConversationAsync(
            _tenantId, userId,
            JsonSerializer.SerializeToElement(new { conversation = new { id = "trusted" } }),
            Guid.NewGuid().ToString(), text, false, null);

    private string UserPrincipal(string? tenantId = null) => Principal(
        (OidUri, _userId), (TidUri, tenantId ?? _tenantId), ("name", "Test User"));

    private string AppPrincipal(string objectId, string clientId, string? tenantId = null) => Principal(
        ("oid", objectId), ("tid", tenantId ?? _tenantId), ("azp", clientId), ("idtyp", "app"));

    private static string Principal(params (string Type, string Value)[] claims) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new
        {
            auth_typ = "aad",
            name_typ = "name",
            role_typ = "roles",
            claims = claims.Select(claim => new { typ = claim.Type, val = claim.Value }),
        }));

    private static HttpRequestMessage Get(
        string path, string? principal = null, IPAddress? remote = null, string? bearer = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        Decorate(request, principal, remote, bearer);
        return request;
    }

    private HttpRequestMessage Post(string path, object body, bool xhr)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        Decorate(request, UserPrincipal(), null, null);
        if (xhr)
        {
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        }
        return request;
    }

    private static void Decorate(HttpRequestMessage request, string? principal, IPAddress? remote, string? bearer)
    {
        if (principal is not null)
        {
            request.Headers.Add("X-MS-CLIENT-PRINCIPAL", principal);
        }
        if (remote is not null)
        {
            request.Headers.Add(RemoteHeader, remote.ToString());
        }
        if (bearer is not null)
        {
            request.Headers.Authorization = new("Bearer", bearer);
        }
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync())).RootElement;
}
