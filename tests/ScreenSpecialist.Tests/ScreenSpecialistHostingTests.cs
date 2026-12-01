using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SkiaSharp;
using TeamsSupport.ScreenSpecialist;

namespace ScreenSpecialist.Tests;

public sealed class ScreenSpecialistHostingTests
{
    private static readonly string LocalToken = new('s', 64);

    [Fact]
    public async Task HealthEndpoints_ReturnOk()
    {
        await using var host = new ScreenSpecialistTestHost();
        using var client = host.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/readiness")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/liveness")).StatusCode);
        using var health = await client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        var body = await health.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("responses", body.GetProperty("protocol").GetString());
    }

    [Fact]
    public async Task ResponsesEndpoint_RejectsMissingOrWrongLocalBearerToken()
    {
        await using var host = new ScreenSpecialistTestHost();
        using var client = host.CreateClient();

        using var missing = await client.PostAsJsonAsync("/responses", new { input = "hello" });
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);

        using var wrong = new HttpRequestMessage(HttpMethod.Post, "/responses")
        {
            Content = JsonContent.Create(new { input = "hello" }),
        };
        wrong.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new string('x', 64));
        using var wrongResponse = await client.SendAsync(wrong);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongResponse.StatusCode);
    }

    [Fact]
    public async Task ResponsesEndpoint_RejectsMalformedCaptureHeaders()
    {
        await using var host = new ScreenSpecialistTestHost();
        using var client = host.CreateClient();

        using var request = AuthorizedRequest(new { input = "inspect" });
        request.Headers.Add(CaptureRequestContext.SessionIdHeader, "not-a-guid");
        request.Headers.Add(CaptureRequestContext.CommandIdHeader, Guid.NewGuid().ToString("D"));
        request.Headers.Add(CaptureRequestContext.CaptureAuthorizedHeader, "true");

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ResponsesEndpoint_CapturesOnAuthorizedTurn_AndFollowUpKeepsTextButNotScreenshot()
    {
        await using var host = new ScreenSpecialistTestHost();
        using var client = host.CreateClient();
        var sessionId = Guid.NewGuid().ToString("D");
        var command1 = Guid.NewGuid().ToString("D");
        var command2 = Guid.NewGuid().ToString("D");

        // Turn 1: authorized capture
        using var turn1Request = AuthorizedRequest(new
        {
            input = "Inspect the shared screen.",
            stream = false,
        });
        turn1Request.Headers.Add(CaptureRequestContext.SessionIdHeader, sessionId);
        turn1Request.Headers.Add(CaptureRequestContext.CommandIdHeader, command1);
        turn1Request.Headers.Add(CaptureRequestContext.CaptureAuthorizedHeader, "true");

        using var turn1Response = await client.SendAsync(turn1Request);
        var turn1Raw = await turn1Response.Content.ReadAsStringAsync();
        Assert.True(turn1Response.IsSuccessStatusCode, $"Turn 1 failed ({turn1Response.StatusCode}): {turn1Raw}");
        using var turn1Doc = JsonDocument.Parse(turn1Raw);
        var responseId1 = turn1Doc.RootElement.GetProperty("id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(responseId1));
        Assert.Equal(1, host.CaptureClient.CaptureCount);
        Assert.Single(host.ChatClient.ObservedCalls);
        Assert.True(host.ChatClient.ObservedCalls[0].HasImage);
        Assert.DoesNotContain("data:image/png", turn1Raw, StringComparison.OrdinalIgnoreCase);

        // Turn 2: follow-up using previous_response_id, capture NOT authorized
        using var turn2Request = AuthorizedRequest(new
        {
            input = "What was the username on my tab?",
            previous_response_id = responseId1,
            stream = false,
        });
        turn2Request.Headers.Add(CaptureRequestContext.SessionIdHeader, sessionId);
        turn2Request.Headers.Add(CaptureRequestContext.CommandIdHeader, command2);
        turn2Request.Headers.Add(CaptureRequestContext.CaptureAuthorizedHeader, "false");

        using var turn2Response = await client.SendAsync(turn2Request);
        var turn2Raw = await turn2Response.Content.ReadAsStringAsync();
        Assert.True(turn2Response.IsSuccessStatusCode, $"Turn 2 failed ({turn2Response.StatusCode}): {turn2Raw}");

        // Must NOT recapture on follow-up
        Assert.Equal(1, host.CaptureClient.CaptureCount);
        Assert.Equal(2, host.ChatClient.ObservedCalls.Count);
        // History keeps the prior turn's text but the screenshot is not persisted.
        Assert.True(
            host.ChatClient.ObservedCalls[1].MessageCount > 1,
            $"Expected persisted conversation history on turn 2, saw {host.ChatClient.ObservedCalls[1].MessageCount} messages.");
        Assert.False(
            host.ChatClient.ObservedCalls[1].HasImage,
            "Turn 1 screenshot must not be persisted in session history.");
        Assert.Contains(ScreenSpecialistAgent.RemovedCapturePlaceholder, host.ChatClient.ObservedCalls[1].Text, StringComparison.Ordinal);
        Assert.Contains("alice-demo", turn2Raw, StringComparison.Ordinal);
    }

    [Fact]
    public void SkillCatalog_LoadsContosoIdentityPortalSkillIntoInstructions()
    {
        var instructions = SkillCatalog.BuildInstructions(ScreenSpecialistAgent.Instructions);

        Assert.Contains("Contoso Identity Portal", instructions, StringComparison.Ordinal);
        Assert.Contains("ERR_MFA_POLICY_STALE", instructions, StringComparison.Ordinal);
        Assert.Contains("Re-sync Authenticator App", instructions, StringComparison.Ordinal);
        Assert.Contains("Refresh Access Token", instructions, StringComparison.Ordinal);
        Assert.Contains("Re-verify Device Compliance", instructions, StringComparison.Ordinal);
    }

    private static HttpRequestMessage AuthorizedRequest(object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/responses")
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", LocalToken);
        return request;
    }

    private sealed class ScreenSpecialistTestHost : WebApplicationFactory<Program>
    {
        private readonly string _sessionDir = Path.Combine(
            Path.GetTempPath(), $"screen-specialist-tests-{Guid.NewGuid():N}");

        public FakeCaptureClient CaptureClient { get; } = new();
        public RecordingChatClient ChatClient { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("TENANT_ID", "00000000-0000-0000-0000-000000000001");
            builder.UseSetting("API_CLIENT_ID", "00000000-0000-0000-0000-000000000002");
            builder.UseSetting("BROKER_URL", "http://127.0.0.1:3000");
            builder.UseSetting("MODEL_ENDPOINT", "https://example.openai.azure.com/openai/v1/");
            builder.UseSetting("MODEL_DEPLOYMENT", "gpt-5.4");
            builder.UseSetting("SUPPORT_LOCAL", "1");
            builder.UseSetting("LOCAL_SERVICE_TOKEN", LocalToken);
            builder.UseSetting("SCREEN_SESSION_STORE_DIR", _sessionDir);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IScreenCaptureClient>();
                services.AddSingleton<IScreenCaptureClient>(CaptureClient);
                services.RemoveAll<IChatClient>();
                services.AddSingleton<IChatClient>(ChatClient);
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            if (Directory.Exists(_sessionDir))
            {
                Directory.Delete(_sessionDir, recursive: true);
            }
        }
    }

    private sealed class FakeCaptureClient : IScreenCaptureClient
    {
        private static readonly byte[] PngBytes = CreateTestPng();
        public int CaptureCount { get; private set; }

        public Task<ScreenCapture> CaptureAsync(
            string sessionId,
            string commandId,
            CancellationToken cancellationToken = default)
        {
            CaptureCount++;
            return Task.FromResult(new ScreenCapture(PngBytes, "image/png"));
        }

        private static byte[] CreateTestPng()
        {
            using var bitmap = new SKBitmap(16, 16);
            bitmap.Erase(SKColors.DarkSlateBlue);
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }
    }

    private sealed record ObservedCall(int MessageCount, bool HasImage, string Text);

    private sealed class RecordingChatClient : IChatClient
    {
        public List<ObservedCall> ObservedCalls { get; } = [];

        public ChatClientMetadata Metadata => new("recording-test");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            var hasImage = list.Any(m => m.Contents.OfType<DataContent>().Any());
            ObservedCalls.Add(new ObservedCall(list.Count, hasImage, string.Join("\n", list.Select(m => m.Text))));
            var reply = hasImage
                ? "I see a GitHub tab signed in as user alice-demo in repo agent-controls-api-demo."
                : "From the previously captured screen, the username shown on your tab is alice-demo.";
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, response.Text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
