using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsSupport.Agent;

namespace SupportAgent.Tests;

public sealed class MagenticOrchestrationTests
{
    private static readonly string LocalToken = new('m', 64);

    [Fact]
    public async Task MagenticOrchestrator_DelegatesAnalyzeTurnToScreenSpecialist_AndConsumesCaptureOnce()
    {
        var sessionId = Guid.NewGuid().ToString("D");
        var commandId = Guid.NewGuid().ToString("D");
        var fakeSpecialist = new RecordingScreenSpecialistClient();
        var fakeChat = new ScriptedMagenticChatClient(speakerToSelect: "ScreenSpecialist");
        var orchestrator = new MagenticSupportOrchestrator(
            fakeChat, fakeSpecialist, NullLogger<MagenticSupportOrchestrator>.Instance);

        var history = JsonSerializer.SerializeToElement(Array.Empty<object>());
        var progress = new List<string>();
        var answer = await orchestrator.AnswerAsync(
            sessionId, commandId, "/analyze check my screen", history, analyze: true,
            onProgress: (status, _) => { progress.Add(status); return Task.CompletedTask; });

        Assert.Contains("alice-demo", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("Planning response…", progress);
        Assert.Contains("Capturing your shared browser tab…", progress);
        var call = Assert.Single(fakeSpecialist.Calls);
        Assert.Equal(sessionId, call.SessionId);
        Assert.Equal(commandId, call.CommandId);
        Assert.True(call.CaptureAuthorized);
    }

    [Fact]
    public async Task MagenticOrchestrator_FollowUpTurn_QueriesScreenSpecialistWithoutCaptureAuthorization()
    {
        var sessionId = Guid.NewGuid().ToString("D");
        var commandId = Guid.NewGuid().ToString("D");
        var fakeSpecialist = new RecordingScreenSpecialistClient();
        var fakeChat = new ScriptedMagenticChatClient(speakerToSelect: "ScreenSpecialist");
        var orchestrator = new MagenticSupportOrchestrator(
            fakeChat, fakeSpecialist, NullLogger<MagenticSupportOrchestrator>.Instance);

        var history = JsonSerializer.SerializeToElement(new[]
        {
            new { role = "user", text = "/analyze check my screen" },
            new { role = "assistant", text = "I see GitHub signed in as alice-demo." },
        });
        var answer = await orchestrator.AnswerAsync(
            sessionId, commandId, "what is the username on my tab?", history, analyze: false);

        Assert.Contains("alice-demo", answer, StringComparison.Ordinal);
        var call = Assert.Single(fakeSpecialist.Calls);
        Assert.Equal(sessionId, call.SessionId);
        Assert.False(call.CaptureAuthorized);
    }

    [Fact]
    public void TurnCaptureContext_AllowsCaptureAtMostOncePerTurn()
    {
        var authorized = new TurnCaptureContext("s1", "c1", captureAuthorized: true);
        Assert.True(authorized.TryConsumeCaptureAuthorization());
        Assert.False(authorized.TryConsumeCaptureAuthorization());

        var unauthorized = new TurnCaptureContext("s1", "c2", captureAuthorized: false);
        Assert.False(unauthorized.TryConsumeCaptureAuthorization());
    }

    [Fact]
    public async Task ScreenSpecialistClient_ChainsPreviousResponseIdPerSession_AndIsolatesSessions()
    {
        var recorded = new List<(string Body, string SessionHeader, string CaptureHeader)>();
        var counter = 0;
        var handler = new DelegateHttpMessageHandler(async request =>
        {
            var body = await request.Content!.ReadAsStringAsync();
            recorded.Add((
                body,
                request.Headers.GetValues("X-Support-Session-Id").Single(),
                request.Headers.GetValues("X-Support-Capture-Authorized").Single()));
            counter++;
            var json = JsonSerializer.Serialize(new
            {
                id = $"resp_{counter}",
                output_text = $"reply-{counter}",
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        });

        var settings = new AgentSettings(
            "tenant", "api", new Uri("http://127.0.0.1:3000"),
            new Uri("https://example.openai.azure.com/openai/v1/"), "gpt-5.4",
            new Uri("http://localhost:3000"), Local: true, LocalServiceToken: LocalToken,
            BotClientId: "bot", ScreenSpecialistUrl: new Uri("http://127.0.0.1:8089/"));
        var store = new ScreenConversationStore();
        var client = new ScreenSpecialistClient(
            new HttpClient(handler), settings, new DummyTokenCredential(), store);

        var r1 = await client.InvokeAsync("session-a", "cmd-1", "analyze", captureAuthorized: true);
        var r2 = await client.InvokeAsync("session-a", "cmd-2", "follow up", captureAuthorized: false);
        var r3 = await client.InvokeAsync("session-b", "cmd-3", "other user", captureAuthorized: false);

        Assert.Equal("reply-1", r1);
        Assert.Equal("reply-2", r2);
        Assert.Equal("reply-3", r3);

        Assert.DoesNotContain("previous_response_id", recorded[0].Body);
        Assert.Equal("true", recorded[0].CaptureHeader);

        Assert.Contains("\"previous_response_id\":\"resp_1\"", recorded[1].Body);
        Assert.Equal("false", recorded[1].CaptureHeader);

        Assert.DoesNotContain("previous_response_id", recorded[2].Body);
        Assert.Equal("session-b", recorded[2].SessionHeader);
    }

    [Fact]
    public async Task ScreenSpecialistClient_StreamsSseDeltasAndFineGrainedStatus_AndDoesNotStoreFailedIds()
    {
        var callNumber = 0;
        var handler = new DelegateHttpMessageHandler(_ =>
        {
            callNumber++;
            if (callNumber == 1)
            {
                var sse = string.Join("\n",
                [
                    "event: response.created",
                    "data: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_stream_1\"}}",
                    "",
                    "event: response.output_item.added",
                    "data: {\"type\":\"response.output_item.added\",\"item\":{\"type\":\"message\"}}",
                    "",
                    "event: response.output_text.delta",
                    "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Hello \"}",
                    "",
                    "event: response.output_text.delta",
                    "data: {\"type\":\"response.output_text.delta\",\"delta\":\"world\"}",
                    "",
                    "event: response.completed",
                    "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_stream_1\",\"status\":\"completed\"}}",
                    "",
                ]);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                });
            }

            var failedSse = string.Join("\n",
            [
                "event: response.failed",
                "data: {\"type\":\"response.failed\",\"response\":{\"id\":\"resp_failed_2\",\"status\":\"failed\",\"error\":{\"code\":\"server_error\"}}}",
                "",
            ]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(failedSse, Encoding.UTF8, "text/event-stream"),
            });
        });

        var settings = new AgentSettings(
            "tenant", "api", new Uri("http://127.0.0.1:3000"),
            new Uri("https://example.openai.azure.com/openai/v1/"), "gpt-5.4",
            new Uri("http://localhost:3000"), Local: true, LocalServiceToken: LocalToken,
            BotClientId: "bot", ScreenSpecialistUrl: new Uri("http://127.0.0.1:8089/"));
        var store = new ScreenConversationStore();
        var client = new ScreenSpecialistClient(
            new HttpClient(handler), settings, new DummyTokenCredential(), store);

        var statuses = new List<string>();
        var text = new StringBuilder();
        await foreach (var evt in client.InvokeStreamingAsync("s-stream", "c1", "analyze", captureAuthorized: true))
        {
            if (evt.StatusUpdate is not null) statuses.Add(evt.StatusUpdate);
            if (evt.TextDelta is not null) text.Append(evt.TextDelta);
        }

        Assert.Equal("Hello world", text.ToString());
        Assert.Equal(
            [
                "Capturing your shared browser tab…",
                "Screenshot captured — inspecting screen details…",
                "Drafting screen findings…",
            ],
            statuses);
        Assert.True(store.TryGetPreviousResponseId("s-stream", out var savedId));
        Assert.Equal("resp_stream_1", savedId);

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in client.InvokeStreamingAsync("s-stream", "c2", "follow up", captureAuthorized: false))
            {
            }
        });
        Assert.True(store.TryGetPreviousResponseId("s-stream", out var afterFailId));
        Assert.Equal("resp_stream_1", afterFailId);
    }

    [Theory]
    [InlineData("/analyze")]
    [InlineData("/analyse")]
    [InlineData("/analyse what error is shown?")]
    [InlineData("analyse my screen")]
    public void ScreenSupportAgent_CaptureRequested_AcceptsUsAndUkSpelling(string text)
    {
        Assert.True(ScreenSupportAgent.CaptureRequested(text));
    }

    [Fact]
    public void AgentSettings_ValidatesScreenSpecialistUrlByMode()
    {
        var baseConfig = new Dictionary<string, string?>
        {
            ["TENANT_ID"] = "t",
            ["API_CLIENT_ID"] = "a",
            ["BROKER_URL"] = "http://127.0.0.1:3000",
            ["MODEL_ENDPOINT"] = "https://example.openai.azure.com/openai/v1/",
            ["PUBLIC_URL"] = "https://example.com",
            ["SUPPORT_LOCAL"] = "1",
            ["LOCAL_SERVICE_TOKEN"] = LocalToken,
            ["Connections:ServiceConnection:Settings:ClientId"] = "bot",
            ["Connections:ServiceConnection:Settings:AuthType"] = "ClientSecret",
            ["Connections:ServiceConnection:Settings:AuthorityEndpoint"] = "https://login.microsoftonline.com/t",
            ["Connections:ServiceConnection:Settings:ClientSecret"] = "secret",
            ["SCREEN_SPECIALIST_URL"] = "http://remote.example.com:8089",
        };
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(baseConfig).Build();
        Assert.Throws<InvalidOperationException>(() => AgentSettings.Load(cfg));

        baseConfig["SCREEN_SPECIALIST_URL"] = "http://127.0.0.1:8089";
        var valid = AgentSettings.Load(
            new ConfigurationBuilder().AddInMemoryCollection(baseConfig).Build());
        Assert.Equal(new Uri("http://127.0.0.1:8089/"), valid.ScreenSpecialistUrl);
    }

    [Theory]
    [InlineData("0", "UserManagedIdentity", true)]
    [InlineData("0", "IdentityProxyManager", true)]
    [InlineData("0", "ClientSecret", false)]
    [InlineData("1", "UserManagedIdentity", false)]
    public void AgentSettings_AcceptsHostedBotAuthTypesOnlyOutsideLocalMode(
        string local, string authType, bool valid)
    {
        var config = new Dictionary<string, string?>
        {
            ["TENANT_ID"] = "t",
            ["API_CLIENT_ID"] = "a",
            ["BROKER_URL"] = local == "1" ? "http://127.0.0.1:3000" : "https://broker.example.com",
            ["MODEL_ENDPOINT"] = "https://example.openai.azure.com/openai/v1/",
            ["PUBLIC_URL"] = "https://example.com",
            ["SUPPORT_LOCAL"] = local,
            ["LOCAL_SERVICE_TOKEN"] = LocalToken,
            ["Connections:ServiceConnection:Settings:ClientId"] = "bot",
            ["Connections:ServiceConnection:Settings:AuthType"] = authType,
            ["Connections:ServiceConnection:Settings:AuthorityEndpoint"] = "https://login.microsoftonline.com/t",
        };
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(config).Build();
        if (valid)
        {
            Assert.Equal("bot", AgentSettings.Load(cfg).BotClientId);
        }
        else
        {
            Assert.Throws<InvalidOperationException>(() => AgentSettings.Load(cfg));
        }
    }

    private sealed record SpecialistCall(string SessionId, string CommandId, string Input, bool CaptureAuthorized);

    private sealed class RecordingScreenSpecialistClient : IScreenSpecialistClient
    {
        public List<SpecialistCall> Calls { get; } = [];

        public Task<string> InvokeAsync(
            string sessionId,
            string commandId,
            string input,
            bool captureAuthorized,
            CancellationToken cancellationToken = default)
        {
            Calls.Add(new SpecialistCall(sessionId, commandId, input, captureAuthorized));
            return Task.FromResult(
                captureAuthorized
                    ? "Observed GitHub tab for user alice-demo in repo agent-controls-api-demo."
                    : "From the previously captured screen, the username on your tab is alice-demo.");
        }
    }

    private sealed class ScriptedMagenticChatClient(string speakerToSelect) : IChatClient
    {
        private int _ledgerCalls;

        public ChatClientMetadata Metadata => new("scripted-magentic");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var combined = string.Join("\n", messages.Select(m => m.Text));
            if (options?.ResponseFormat is ChatResponseFormatJson ||
                combined.Contains("is_request_satisfied", StringComparison.OrdinalIgnoreCase))
            {
                _ledgerCalls++;
                var satisfied = _ledgerCalls >= 2;
                var ledgerJson = JsonSerializer.Serialize(new
                {
                    is_request_satisfied = new { reason = satisfied ? "Specialist answered." : "Need specialist.", answer = satisfied },
                    is_in_loop = new { reason = "No loop.", answer = false },
                    is_progress_being_made = new { reason = "Making progress.", answer = true },
                    next_speaker = new { reason = "Delegate to specialist.", answer = speakerToSelect },
                    instruction_or_question = new { reason = "Ask specialist.", answer = "Answer the user's screen question." },
                });
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, ledgerJson)));
            }

            if (combined.Contains("alice-demo", StringComparison.Ordinal))
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(
                    ChatRole.Assistant,
                    "The username shown on your shared tab is alice-demo.")));
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(
                ChatRole.Assistant,
                "Plan: Ask ScreenSpecialist for the screen observation and report it concisely.")));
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

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }

    private sealed class DummyTokenCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("unused", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AccessToken("unused", DateTimeOffset.UtcNow.AddHours(1)));
    }
}
