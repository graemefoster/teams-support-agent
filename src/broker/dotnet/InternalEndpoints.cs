using System.Text.Json;

namespace TeamsSupport.Web;

/// <summary>
/// Service-to-service routes under <c>/internal</c> for the orchestrator and, through the AI
/// Gateway, the screen specialist's MCP capture tool.
/// </summary>
public static class InternalEndpoints
{
    private const int MaxConversationReferenceLength = 4000;

    /// <summary>Maps the internal routes and the MCP endpoint behind the service caller policy.</summary>
    public static RouteGroupBuilder MapInternalApi(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/internal").RequireAuthorization(BrokerPolicies.ServiceCaller);
        api.MapPost("/bind", BindAsync);
        api.MapGet("/sessions/{id}", GetSessionAsync);
        var commands = api.MapGroup("/sessions/{id}/commands/{commandId}");
        commands.MapGet("", GetCommandAsync);
        commands.MapPost("/claim", ClaimAsync);
        commands.MapPost("/complete", CompleteAsync);
        commands.MapPost("/fail", FailAsync);
        commands.MapPost("/delivery", DeliveryAsync);
        api.MapMcp("/mcp");
        api.MapFallback("{**path}", ApiErrors.RouteNotFound);
        return api;
    }

    /// <summary>Binds a Teams message to the user's session and queues it as a command.</summary>
    private static async Task<IResult> BindAsync(
        BindRequest input, Broker broker, CancellationToken cancellationToken)
    {
        EnsureBoundedConversationReference(input.ConversationReference);
        return Results.Json(await broker.BindConversationAsync(
            RequestValidation.Uuid(input.TenantId),
            RequestValidation.Uuid(input.UserId),
            input.ConversationReference,
            RequestValidation.Text(input.ActivityId, "activityId", 256),
            RequestValidation.Text(input.Text, "text", 4000),
            input.Analyze,
            input.ExpectedSessionId is null ? null : RequestValidation.Uuid(input.ExpectedSessionId),
            cancellationToken));
    }

    /// <summary>Returns the full session, including the transcript, to the orchestrator.</summary>
    private static async Task<IResult> GetSessionAsync(
        string id, Broker broker, CancellationToken cancellationToken) =>
        Results.Json(await broker.InternalSessionAsync(RequestValidation.Uuid(id), cancellationToken));

    /// <summary>Returns a command with its session history.</summary>
    private static async Task<IResult> GetCommandAsync(
        string id, string commandId, Broker broker, CancellationToken cancellationToken) =>
        Results.Json(await broker.GetCommandAsync(
            RequestValidation.Uuid(id), RequestValidation.Uuid(commandId), cancellationToken));

    /// <summary>Claims a queued command for processing.</summary>
    private static async Task<IResult> ClaimAsync(
        string id, string commandId, Broker broker, CancellationToken cancellationToken) =>
        Results.Json(await broker.ClaimAsync(
            RequestValidation.Uuid(id), RequestValidation.Uuid(commandId), cancellationToken));

    /// <summary>Records the orchestrator's reply for a running command.</summary>
    private static async Task<IResult> CompleteAsync(
        string id, string commandId, CompleteRequest input, Broker broker,
        CancellationToken cancellationToken)
    {
        await broker.CompleteAsync(
            RequestValidation.Uuid(id), RequestValidation.Uuid(commandId),
            RequestValidation.Text(input.Text, "text", 4000),
            RequestValidation.ResponseId(input.SpecialistResponseId), cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Marks an active command as failed.</summary>
    private static async Task<IResult> FailAsync(
        string id, string commandId, FailureRequest input, Broker broker,
        CancellationToken cancellationToken)
    {
        await broker.FailAsync(
            RequestValidation.Uuid(id), RequestValidation.Uuid(commandId),
            RequestValidation.Text(input.Message, "message", 512), cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Records whether the reply reached Teams.</summary>
    private static async Task<IResult> DeliveryAsync(
        string id, string commandId, DeliveryRequest input, Broker broker,
        CancellationToken cancellationToken)
    {
        if (input.Status is not ("sent" or "failed" or "uncertain"))
        {
            throw ApiException.Invalid("A valid delivery status is required.");
        }
        await broker.DeliveryAsync(
            RequestValidation.Uuid(id), RequestValidation.Uuid(commandId), input.Status, cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Requires a JSON object conversation reference of bounded size.</summary>
    private static void EnsureBoundedConversationReference(JsonElement reference)
    {
        if (reference.ValueKind != JsonValueKind.Object ||
            reference.GetRawText().Length > MaxConversationReferenceLength)
        {
            throw ApiException.Invalid("A bounded conversationReference object is required.");
        }
    }
}
