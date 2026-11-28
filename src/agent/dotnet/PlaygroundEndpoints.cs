using System.Net;
using System.Text.Json;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Core.Serialization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace TeamsSupport.Agent;

public sealed class PlaygroundOptions
{
    public bool Enabled { get; set; }
    public string UserId { get; set; } = "";
}

public static class PlaygroundEndpoints
{
    public static void AddPlayground(
        this WebApplicationBuilder builder, AgentSettings settings)
    {
        builder.Services.AddOptions<PlaygroundOptions>()
            .BindConfiguration("Playground")
            .Validate(options => !options.Enabled ||
                settings.Local && builder.Environment.IsDevelopment(),
                "Playground requires SUPPORT_LOCAL=1 and the Development environment.")
            .Validate(options => !options.Enabled || Guid.TryParse(options.UserId, out _),
                "Playground:UserId must identify the simulated local user.")
            .ValidateOnStart();
        builder.Services.AddTransient<TeamsSsoValidationMiddleware>();
        builder.Services.AddHttpClient("playground-connector");
    }

    public static void MapPlayground(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<PlaygroundOptions>>().Value;
        if (!options.Enabled) return;
        app.Logger.LogWarning(
            "Local Playground simulation is enabled. Its identity is not a signed-in Teams user.");

        app.MapPost("/playground/messages", async (
            HttpContext http, AgentSettings settings, IAgent agent,
            TeamsSsoValidationMiddleware validation, IHttpClientFactory httpClientFactory,
            CancellationToken cancellationToken) =>
        {
            if (!IsLocalRequest(http.Request))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            if (!http.Request.HasJsonContentType())
            {
                return Results.BadRequest(new { error = "A JSON Activity is required." });
            }
            var size = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (size is { IsReadOnly: false }) size.MaxRequestBodySize = 64 * 1024;
            Activity? activity;
            try
            {
                activity = await http.Request.ReadFromJsonAsync<Activity>(
                    ProtocolJsonSerializer.SerializationOptions, cancellationToken);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "A valid JSON Activity is required." });
            }
            if (activity?.Type is ActivityTypes.InstallationUpdate or ActivityTypes.ConversationUpdate)
            {
                return Results.Json(new { activities = Array.Empty<Activity>() },
                    ProtocolJsonSerializer.SerializationOptions);
            }
            var isExpectReplies = string.Equals(
                activity?.DeliveryMode, "expectReplies", StringComparison.OrdinalIgnoreCase);
            var isDefaultDelivery = string.IsNullOrEmpty(activity?.DeliveryMode) ||
                string.Equals(activity.DeliveryMode, "default", StringComparison.OrdinalIgnoreCase);
            Uri? loopbackConnector = null;
            if (!isExpectReplies && isDefaultDelivery &&
                Uri.TryCreate(activity?.ServiceUrl, UriKind.Absolute, out var candidate) &&
                IsLoopbackHttpUri(candidate))
            {
                loopbackConnector = candidate;
            }
            if (activity?.Type != ActivityTypes.Message ||
                (!isExpectReplies && loopbackConnector is null) ||
                string.IsNullOrEmpty(activity.Conversation?.Id) ||
                string.IsNullOrEmpty(activity.Id))
            {
                return Results.BadRequest(new
                {
                    error = "Use a message Activity with expectReplies delivery or a loopback serviceUrl, activity ID, and conversation ID.",
                });
            }
            var rawConversationId = activity.Conversation.Id;
            if ((activity.Text ?? "").Trim().ToLowerInvariant() is "/me" or "me" or "/signout" or "signout")
            {
                var reply = new Activity
                {
                    Type = ActivityTypes.Message,
                    Text = "Playground uses a simulated local identity. Delegated Graph sign-in must be tested in Teams.",
                };
                if (loopbackConnector is not null)
                {
                    var connectorAdapter = new PlaygroundAdapter(
                        httpClientFactory.CreateClient("playground-connector"),
                        loopbackConnector,
                        rawConversationId);
                    await connectorAdapter.SendActivityDirectAsync(reply, cancellationToken);
                    return Results.Ok();
                }
                return Results.Json(new { activities = new[] { reply } },
                    ProtocolJsonSerializer.SerializationOptions);
            }

            activity.ChannelId = Channels.Msteams;
            activity.ChannelData = new { tenant = new { id = settings.TenantId } };
            activity.From = new ChannelAccount { Id = options.UserId, AadObjectId = options.UserId };
            activity.Recipient = new ChannelAccount { Id = settings.BotClientId };
            activity.Conversation = new ConversationAccount
            {
                Id = $"playground:{rawConversationId}",
                ConversationType = "personal",
                TenantId = settings.TenantId,
            };
            // Never contact external connector URLs; only loopback Playground connector is permitted in default mode.
            activity.ServiceUrl = "https://smba.trafficmanager.net/playground/";
            activity.DeliveryMode = isExpectReplies ? "expectReplies" : null;
            var adapter = loopbackConnector is not null
                ? new PlaygroundAdapter(
                    httpClientFactory.CreateClient("playground-connector"),
                    loopbackConnector,
                    rawConversationId)
                : new PlaygroundAdapter();
            adapter.Use(validation);
            var replies = await adapter.ProcessAsync(activity, agent, cancellationToken);
            if (loopbackConnector is not null)
            {
                return Results.Ok();
            }
            return Results.Json(new { activities = replies }, ProtocolJsonSerializer.SerializationOptions);
        }).AllowAnonymous();
    }

    public static bool IsLoopbackHttpUri(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttp &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        string.IsNullOrEmpty(uri.Query) &&
        string.IsNullOrEmpty(uri.Fragment) &&
        (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
         (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address)));

    public static bool IsLocalRequest(HttpRequest request)
    {
        static bool LocalHost(string host) =>
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);

        if (request.HttpContext.Connection.RemoteIpAddress is not { } remote ||
            !IPAddress.IsLoopback(remote) ||
            !LocalHost(request.Host.Host) ||
            request.Headers.ContainsKey("X-Forwarded-For") ||
            request.Headers.ContainsKey("Forwarded"))
        {
            return false;
        }
        return !request.Headers.TryGetValue("Origin", out var origin) ||
            Uri.TryCreate(origin.ToString(), UriKind.Absolute, out var uri) && LocalHost(uri.Host);
    }

    private sealed class PlaygroundAdapter(
        HttpClient? connectorClient = null,
        Uri? connectorBaseUrl = null,
        string? rawConversationId = null) : ChannelAdapter
    {
        private readonly List<IActivity> _replies = [];

        public async Task<IReadOnlyList<IActivity>> ProcessAsync(
            Activity activity, IAgent agent, CancellationToken cancellationToken)
        {
            using var context = new TurnContext(this, activity);
            await RunPipelineAsync(context, agent.OnTurnAsync, cancellationToken);
            return _replies;
        }

        public async Task<ResourceResponse> SendActivityDirectAsync(
            IActivity activity, CancellationToken cancellationToken)
        {
            var baseText = connectorBaseUrl!.AbsoluteUri.TrimEnd('/');
            var url = $"{baseText}/v3/conversations/{Uri.EscapeDataString(rawConversationId!)}/activities";
            using var response = await connectorClient!.PostAsJsonAsync(
                url, activity, ProtocolJsonSerializer.SerializationOptions, cancellationToken);
            response.EnsureSuccessStatusCode();
            try
            {
                var body = await response.Content.ReadFromJsonAsync<ResourceResponse>(
                    ProtocolJsonSerializer.SerializationOptions, cancellationToken);
                if (!string.IsNullOrEmpty(body?.Id))
                {
                    return body;
                }
            }
            catch (JsonException)
            {
            }
            return new ResourceResponse(Guid.NewGuid().ToString());
        }

        public override async Task<ResourceResponse[]> SendActivitiesAsync(
            ITurnContext context, IActivity[] activities, CancellationToken cancellationToken)
        {
            if (connectorClient is null || connectorBaseUrl is null || rawConversationId is null)
            {
                _replies.AddRange(activities);
                return activities.Select(_ => new ResourceResponse(
                    Guid.NewGuid().ToString())).ToArray();
            }

            var responses = new ResourceResponse[activities.Length];
            for (var i = 0; i < activities.Length; i++)
            {
                var activity = activities[i];
                if (activity.Conversation is not null)
                {
                    activity.Conversation = new ConversationAccount
                    {
                        Id = rawConversationId,
                        ConversationType = activity.Conversation.ConversationType,
                        TenantId = activity.Conversation.TenantId,
                    };
                }
                responses[i] = await SendActivityDirectAsync(activity, cancellationToken);
            }
            return responses;
        }
    }
}
