using System.Net;
using System.Net.Http.Json;
using Azure.Core;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsSupport.Agent;

namespace SupportAgent.Tests;

public sealed class TeamsSsoValidationMiddlewareTests
{
    private const string TenantId = "tenant";
    private const string UserId = "user";
    private const string ConversationId = "conversation";
    private const string SessionId = "11111111-1111-1111-1111-111111111111";

    [Theory]
    [InlineData(ActivityTypes.Message, null)]
    [InlineData(ActivityTypes.Invoke, "signin/tokenExchange")]
    [InlineData(ActivityTypes.Invoke, "signin/verifyState")]
    [InlineData(ActivityTypes.Event, "tokens/response")]
    public async Task ValidPersonalMessagesAndOAuthCallbacksRunNext(string type, string? name)
    {
        using var http = new HttpClient(new SessionHandler());
        var adapter = new RecordingAdapter();
        using var context = new TurnContext(adapter, CreateActivity(type, name));
        using var cancellation = new CancellationTokenSource();
        var calls = 0;

        await CreateMiddleware(http).OnTurnAsync(context, token =>
        {
            Assert.Equal(cancellation.Token, token);
            calls++;
            return Task.CompletedTask;
        }, cancellation.Token);

        Assert.Equal(1, calls);
        Assert.Empty(adapter.Sent);
    }

    [Theory]
    [InlineData(ActivityTypes.Message, null, "tenant")]
    [InlineData(ActivityTypes.Message, null, "user")]
    [InlineData(ActivityTypes.Message, null, "conversation")]
    [InlineData(ActivityTypes.Message, null, "service")]
    [InlineData(ActivityTypes.Invoke, "signin/tokenExchange", "tenant")]
    [InlineData(ActivityTypes.Invoke, "signin/tokenExchange", "user")]
    [InlineData(ActivityTypes.Invoke, "signin/tokenExchange", "conversation")]
    [InlineData(ActivityTypes.Invoke, "signin/verifyState", "tenant")]
    [InlineData(ActivityTypes.Invoke, "signin/verifyState", "user")]
    [InlineData(ActivityTypes.Invoke, "signin/verifyState", "conversation")]
    [InlineData(ActivityTypes.Event, "tokens/response", "user")]
    public async Task InvalidContextsRejectBeforeNext(string type, string? name, string invalid)
    {
        var activity = CreateActivity(type, name);
        switch (invalid)
        {
            case "tenant": activity.Conversation.TenantId = "another-tenant"; break;
            case "user": activity.From.AadObjectId = null; break;
            case "conversation": activity.Conversation.ConversationType = "groupChat"; break;
            case "service": activity.ServiceUrl = "https://attacker.example"; break;
        }
        using var http = new HttpClient(new SessionHandler());
        var adapter = new RecordingAdapter();
        using var context = new TurnContext(adapter, activity);
        var calls = 0;

        await CreateMiddleware(http).OnTurnAsync(context, _ =>
        {
            calls++;
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal(0, calls);
        var rejection = Assert.Single(adapter.Sent);
        if (type == ActivityTypes.Invoke)
        {
            Assert.Equal(ActivityTypes.InvokeResponse, rejection.Type);
            Assert.Equal(403, Assert.IsType<InvokeResponse>(rejection.Value).Status);
        }
        else
        {
            Assert.Equal(ActivityTypes.Message, rejection.Type);
            Assert.Contains("signed-in users", rejection.Text);
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("session", false)]
    [InlineData("tenant", false)]
    [InlineData("user", false)]
    [InlineData("conversation", false)]
    [InlineData("missing", false)]
    public async Task AnalyzeGroupChatRequiresTheServerHeldBinding(string? invalid, bool expected)
    {
        var handler = new SessionHandler(invalid);
        using var http = new HttpClient(handler);
        var activity = CreateActivity(ActivityTypes.Message, null);
        activity.Conversation.ConversationType = "groupChat";
        activity.Value = new { action = "analyze", sessionId = SessionId };
        var adapter = new RecordingAdapter();
        using var context = new TurnContext(adapter, activity);
        var calls = 0;

        await CreateMiddleware(http).OnTurnAsync(context, _ =>
        {
            calls++;
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal($"/internal/sessions/{SessionId}", handler.Path);
        Assert.Equal(expected ? 1 : 0, calls);
        Assert.Equal(expected ? 0 : 1, adapter.Sent.Count);
    }

    [Fact]
    public async Task AnalyzeWithoutSessionBindingRejectsWithoutCallingBroker()
    {
        var handler = new SessionHandler();
        using var http = new HttpClient(handler);
        var activity = CreateActivity(ActivityTypes.Message, null);
        activity.Value = new { action = "analyze" };
        var adapter = new RecordingAdapter();
        using var context = new TurnContext(adapter, activity);

        await CreateMiddleware(http).OnTurnAsync(context,
            _ => throw new InvalidOperationException("Rejected callbacks must not run next."),
            CancellationToken.None);

        Assert.Null(handler.Path);
        Assert.Single(adapter.Sent);
    }

    private static Activity CreateActivity(string type, string? name) => new()
    {
        Type = type,
        Name = name,
        Text = "/me",
        ChannelId = Channels.Msteams,
        ServiceUrl = "https://smba.trafficmanager.net/amer/",
        From = new ChannelAccount { Id = "teams-user", AadObjectId = UserId },
        Recipient = new ChannelAccount { Id = "bot" },
        Conversation = new ConversationAccount
        {
            Id = ConversationId,
            TenantId = TenantId,
            ConversationType = "personal",
        },
    };

    private static TeamsSsoValidationMiddleware CreateMiddleware(HttpClient http)
    {
        var settings = new AgentSettings(
            TenantId, "api", new Uri("http://localhost"),
            new Uri("https://model.example"), "model",
            new Uri("https://companion.example"), true, "test-token", "bot");
        return new TeamsSsoValidationMiddleware(settings,
            new BrokerClient(http, settings, new UnusedCredential()),
            NullLogger<TeamsSsoValidationMiddleware>.Instance);
    }

    private sealed class RecordingAdapter : ChannelAdapter
    {
        public List<IActivity> Sent { get; } = [];

        public override Task<ResourceResponse[]> SendActivitiesAsync(
            ITurnContext turnContext, IActivity[] activities, CancellationToken cancellationToken)
        {
            Sent.AddRange(activities);
            return Task.FromResult(activities.Select(_ => new ResourceResponse("reply")).ToArray());
        }
    }

    private sealed class SessionHandler(string? invalid = null) : HttpMessageHandler
    {
        public string? Path { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Path = request.RequestUri?.AbsolutePath;
            Assert.Equal(HttpMethod.Get, request.Method);
            return Task.FromResult(new HttpResponseMessage(
                invalid == "missing" ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    id = invalid == "session" ? "another-session" : SessionId,
                    tenantId = invalid == "tenant" ? "another-tenant" : TenantId,
                    userId = invalid == "user" ? "another-user" : UserId,
                    conversationReference = new
                    {
                        channelId = "msteams",
                        conversation = new
                        {
                            id = invalid == "conversation" ? "another-conversation" : ConversationId,
                            conversationType = "personal",
                        },
                    },
                }),
            });
        }
    }

    private sealed class UnusedCredential : TokenCredential
    {
        public override AccessToken GetToken(
            TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Local requests must not acquire tokens.");

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Local requests must not acquire tokens.");
    }
}
