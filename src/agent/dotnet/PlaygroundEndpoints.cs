using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Core.Serialization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace TeamsSupport.Agent;

/// <summary>Settings for the local-only Playground endpoint that simulates a Teams user.</summary>
public sealed class PlaygroundOptions
{
    public bool Enabled { get; set; }
    public string UserId { get; set; } = "";
}

/// <summary>
/// Local development endpoint that replays Activities as a fixed simulated Teams user
/// through the same validation middleware and agent as production.
/// </summary>
public static class PlaygroundEndpoints
{
    private const int MaxActivityBytes = 64 * 1024;

    /// <summary>
    /// Registers Playground options (allowed only for local Development hosts with a
    /// simulated user ID), the validation middleware and the loopback connector client.
    /// </summary>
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
        builder.Services.AddTransient<TeamsMessageValidationMiddleware>();
        builder.Services.AddHttpClient("playground-connector");
    }

    /// <summary>Maps <c>POST /playground/messages</c> when the Playground is enabled.</summary>
    public static void MapPlayground(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<PlaygroundOptions>>().Value;
        if (!options.Enabled) return;
        app.Logger.LogWarning(
            "Local Playground simulation is enabled. Its identity is not a signed-in Teams user.");

        app.MapPost("/playground/messages", (
            HttpContext http, AgentSettings settings, IAgent agent,
            TeamsMessageValidationMiddleware validation, IHttpClientFactory httpClientFactory,
            CancellationToken cancellationToken) =>
            HandleMessageAsync(
                http, options, settings, agent, validation, httpClientFactory, cancellationToken))
            .AllowAnonymous();
    }

    /// <summary>
    /// Accepts a local JSON message Activity, rewrites it as a personal Teams message from
    /// the simulated user and runs it through the agent. Replies are returned inline for
    /// expectReplies delivery or posted to a loopback connector for default delivery.
    /// </summary>
    private static async Task<IResult> HandleMessageAsync(
        HttpContext http,
        PlaygroundOptions options,
        AgentSettings settings,
        IAgent agent,
        TeamsMessageValidationMiddleware validation,
        IHttpClientFactory httpClientFactory,
        CancellationToken cancellationToken)
    {
        if (!IsLocalRequest(http.Request))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        if (!http.Request.HasJsonContentType())
        {
            return Results.BadRequest(new { error = "A JSON Activity is required." });
        }
        LimitRequestBodySize(http);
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
        return await ProcessActivityAsync(
            activity, options, settings, agent, validation, httpClientFactory, cancellationToken);
    }

    private static void LimitRequestBodySize(HttpContext http)
    {
        var size = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (size is { IsReadOnly: false }) size.MaxRequestBodySize = MaxActivityBytes;
    }

    /// <summary>
    /// Acknowledges conversation lifecycle Activities with no replies, rejects unsupported
    /// Activities, then runs a supported message through the Playground adapter.
    /// </summary>
    private static async Task<IResult> ProcessActivityAsync(
        Activity? activity,
        PlaygroundOptions options,
        AgentSettings settings,
        IAgent agent,
        TeamsMessageValidationMiddleware validation,
        IHttpClientFactory httpClientFactory,
        CancellationToken cancellationToken)
    {
        if (activity?.Type is ActivityTypes.InstallationUpdate or ActivityTypes.ConversationUpdate)
        {
            return Results.Json(new { activities = Array.Empty<Activity>() },
                ProtocolJsonSerializer.SerializationOptions);
        }
        var isExpectReplies = string.Equals(
            activity?.DeliveryMode, "expectReplies", StringComparison.OrdinalIgnoreCase);
        var loopbackConnector = isExpectReplies ? null : LoopbackConnector(activity);
        if (!IsSupportedMessage(activity, isExpectReplies, loopbackConnector))
        {
            return Results.BadRequest(new
            {
                error = "Use a message Activity with expectReplies delivery or a loopback serviceUrl, activity ID, and conversation ID.",
            });
        }
        var rawConversationId = activity.Conversation!.Id;
        ApplySimulatedTeamsContext(activity, settings, options, rawConversationId, isExpectReplies);
        var adapter = CreateAdapter(httpClientFactory, loopbackConnector, rawConversationId);
        adapter.Use(validation);
        var replies = await adapter.ProcessAsync(activity, agent, cancellationToken);
        return loopbackConnector is not null
            ? Results.Ok()
            : Results.Json(new { activities = replies }, ProtocolJsonSerializer.SerializationOptions);
    }

    /// <summary>Creates an adapter that posts replies to the loopback connector, or collects them when there is none.</summary>
    private static PlaygroundAdapter CreateAdapter(
        IHttpClientFactory httpClientFactory, Uri? loopbackConnector, string rawConversationId) =>
        loopbackConnector is not null
            ? new PlaygroundAdapter(
                httpClientFactory.CreateClient("playground-connector"),
                loopbackConnector,
                rawConversationId)
            : new PlaygroundAdapter();

    /// <summary>Returns the Activity's serviceUrl when default delivery targets a loopback HTTP connector.</summary>
    private static Uri? LoopbackConnector(Activity? activity)
    {
        var isDefaultDelivery = string.IsNullOrEmpty(activity?.DeliveryMode) ||
            string.Equals(activity.DeliveryMode, "default", StringComparison.OrdinalIgnoreCase);
        return isDefaultDelivery &&
            Uri.TryCreate(activity?.ServiceUrl, UriKind.Absolute, out var candidate) &&
            IsLoopbackHttpUri(candidate)
                ? candidate
                : null;
    }

    /// <summary>Requires a message with IDs and either expectReplies delivery or a loopback connector.</summary>
    private static bool IsSupportedMessage(
        [NotNullWhen(true)] Activity? activity, bool isExpectReplies, Uri? loopbackConnector) =>
        activity?.Type == ActivityTypes.Message &&
        (isExpectReplies || loopbackConnector is not null) &&
        !string.IsNullOrEmpty(activity.Conversation?.Id) &&
        !string.IsNullOrEmpty(activity.Id);

    /// <summary>
    /// Overwrites channel, tenant, sender, recipient and conversation so the Activity is a
    /// personal Teams message from the configured simulated user. The serviceUrl is replaced
    /// with a fixed Teams URL so the agent never contacts a caller-supplied connector;
    /// only the Playground adapter's loopback connector is used for default delivery.
    /// </summary>
    private static void ApplySimulatedTeamsContext(
        Activity activity,
        AgentSettings settings,
        PlaygroundOptions options,
        string rawConversationId,
        bool isExpectReplies)
    {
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
        activity.ServiceUrl = "https://smba.trafficmanager.net/playground/";
        activity.DeliveryMode = isExpectReplies ? "expectReplies" : null;
    }

    /// <summary>Returns whether the URI is a plain loopback HTTP URL with no credentials, query or fragment.</summary>
    public static bool IsLoopbackHttpUri(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttp &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        string.IsNullOrEmpty(uri.Query) &&
        string.IsNullOrEmpty(uri.Fragment) &&
        (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
         (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address)));

    /// <summary>
    /// Returns whether the request came directly from this machine: loopback remote address
    /// and host, no forwarding headers, and any Origin header also local.
    /// </summary>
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

    /// <summary>
    /// In-process channel adapter for the Playground. Collects replies for expectReplies
    /// delivery, or posts them to a loopback connector under the caller's raw conversation ID.
    /// </summary>
    private sealed class PlaygroundAdapter(
        HttpClient? connectorClient = null,
        Uri? connectorBaseUrl = null,
        string? rawConversationId = null) : ChannelAdapter
    {
        private readonly List<IActivity> _replies = [];

        /// <summary>Runs the middleware pipeline and agent for one Activity and returns any collected replies.</summary>
        public async Task<IReadOnlyList<IActivity>> ProcessAsync(
            Activity activity, IAgent agent, CancellationToken cancellationToken)
        {
            using var context = new TurnContext(this, activity);
            await RunPipelineAsync(context, agent.OnTurnAsync, cancellationToken);
            return _replies;
        }

        /// <summary>
        /// Posts one Activity to the loopback connector. Uses the connector's resource ID when
        /// it returns a readable one, otherwise a generated ID.
        /// </summary>
        public async Task<ResourceResponse> SendActivityDirectAsync(
            IActivity activity, CancellationToken cancellationToken)
        {
            var baseText = connectorBaseUrl!.AbsoluteUri.TrimEnd('/');
            var url = $"{baseText}/v3/conversations/{Uri.EscapeDataString(rawConversationId!)}/activities";
            using var response = await connectorClient!.PostAsJsonAsync(
                url, activity, ProtocolJsonSerializer.SerializationOptions, cancellationToken);
            response.EnsureSuccessStatusCode();
            return await TryReadResourceResponseAsync(response, cancellationToken) ??
                new ResourceResponse(Guid.NewGuid().ToString());
        }

        /// <summary>Reads a resource response with a non-empty ID; returns null for empty or non-JSON bodies.</summary>
        private static async Task<ResourceResponse?> TryReadResourceResponseAsync(
            HttpResponseMessage response, CancellationToken cancellationToken)
        {
            try
            {
                var body = await response.Content.ReadFromJsonAsync<ResourceResponse>(
                    ProtocolJsonSerializer.SerializationOptions, cancellationToken);
                return string.IsNullOrEmpty(body?.Id) ? null : body;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>Collects replies in memory, or forwards each to the loopback connector when one is configured.</summary>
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
                RestoreRawConversationId(activities[i], rawConversationId);
                responses[i] = await SendActivityDirectAsync(activities[i], cancellationToken);
            }
            return responses;
        }

        /// <summary>Replaces the simulated <c>playground:</c> conversation ID with the caller's original ID.</summary>
        private static void RestoreRawConversationId(IActivity activity, string rawConversationId)
        {
            if (activity.Conversation is null)
            {
                return;
            }
            activity.Conversation = new ConversationAccount
            {
                Id = rawConversationId,
                ConversationType = activity.Conversation.ConversationType,
                TenantId = activity.Conversation.TenantId,
            };
        }
    }
}
