using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Azure.Core;

namespace TeamsSupport.Agent;

/// <summary>One streamed item from the screen specialist: a chunk of answer text or a progress status.</summary>
public sealed record ScreenSpecialistStreamEvent(
    string? TextDelta = null,
    string? StatusUpdate = null);

/// <summary>Calls the Foundry-hosted screen specialist through the Responses API.</summary>
public interface IScreenSpecialistClient
{
    /// <summary>Sends one request and returns the specialist's complete answer.</summary>
    Task<string> InvokeAsync(
        string sessionId,
        string commandId,
        string input,
        bool captureAuthorized,
        CancellationToken cancellationToken = default);

    /// <summary>Streams the answer; the default implementation yields the non-streaming answer as one chunk.</summary>
    async IAsyncEnumerable<ScreenSpecialistStreamEvent> InvokeStreamingAsync(
        string sessionId,
        string commandId,
        string input,
        bool captureAuthorized,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var text = await InvokeAsync(
            sessionId, commandId, input, captureAuthorized, cancellationToken);
        yield return new ScreenSpecialistStreamEvent(TextDelta: text);
    }
}

/// <summary>
/// Tracks the specialist's latest Responses ID per support session for the duration of a
/// turn so follow-up requests continue the same specialist conversation.
/// </summary>
public sealed class ScreenConversationStore
{
    private readonly ConcurrentDictionary<string, string> _previousResponseIds = new(StringComparer.Ordinal);

    public bool TryGetPreviousResponseId(string sessionId, out string previousResponseId) =>
        _previousResponseIds.TryGetValue(sessionId, out previousResponseId!);

    public void SetPreviousResponseId(string sessionId, string responseId) =>
        _previousResponseIds[sessionId] = responseId;

    /// <summary>
    /// Starts a turn from the response ID the broker persisted for the session (or none).
    /// The broker is the source of truth; <see cref="End"/> hands the new ID back to it.
    /// </summary>
    public void Begin(string sessionId, string? previousResponseId)
    {
        if (string.IsNullOrWhiteSpace(previousResponseId))
        {
            _previousResponseIds.TryRemove(sessionId, out _);
        }
        else
        {
            _previousResponseIds[sessionId] = previousResponseId;
        }
    }

    /// <summary>Ends the turn, removing and returning the latest response ID for the broker to persist.</summary>
    public string? End(string sessionId) =>
        _previousResponseIds.TryRemove(sessionId, out var responseId) ? responseId : null;
}

/// <summary>
/// HTTP client for the screen specialist's Responses endpoint. Sends support session and
/// capture-consent metadata, chains turns via <c>previous_response_id</c> and parses both
/// JSON and server-sent-event responses.
/// </summary>
public sealed class ScreenSpecialistClient(
    HttpClient client,
    AgentSettings settings,
    TokenCredential credential,
    ScreenConversationStore conversationStore,
    ILogger<ScreenSpecialistClient>? logger = null) : IScreenSpecialistClient
{
    /// <inheritdoc />
    public async Task<string> InvokeAsync(
        string sessionId,
        string commandId,
        string input,
        bool captureAuthorized,
        CancellationToken cancellationToken = default)
    {
        using var request = await CreateRequestAsync(
            sessionId, commandId, input, captureAuthorized, stream: false, cancellationToken);

        using var response = await client.SendAsync(request, cancellationToken);
        EnsureSuccessResponse(response);
        return await ReadJsonAnswerAsync(response, sessionId, commandId, cancellationToken);
    }

    /// <summary>
    /// Streams the specialist's answer with progress statuses. Falls back to a single text
    /// chunk when the endpoint replies with JSON instead of an event stream.
    /// </summary>
    public async IAsyncEnumerable<ScreenSpecialistStreamEvent> InvokeStreamingAsync(
        string sessionId,
        string commandId,
        string input,
        bool captureAuthorized,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return new ScreenSpecialistStreamEvent(
            StatusUpdate: captureAuthorized
                ? "Capturing your shared browser tab…"
                : "Checking the earlier screen analysis…");

        using var request = await CreateRequestAsync(
            sessionId, commandId, input, captureAuthorized, stream: true, cancellationToken);

        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureSuccessResponse(response);

        var events = IsEventStream(response)
            ? ReadEventStreamAsync(response, sessionId, commandId, captureAuthorized, cancellationToken)
            : ReadJsonAsStreamAsync(response, sessionId, commandId, cancellationToken);
        await foreach (var evt in events)
        {
            yield return evt;
        }
    }

    private static bool IsEventStream(HttpResponseMessage response) =>
        string.Equals(
            response.Content.Headers.ContentType?.MediaType,
            "text/event-stream",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>Yields a non-streaming JSON answer as a single text chunk.</summary>
    private async IAsyncEnumerable<ScreenSpecialistStreamEvent> ReadJsonAsStreamAsync(
        HttpResponseMessage response,
        string sessionId,
        string commandId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var text = await ReadJsonAnswerAsync(response, sessionId, commandId, cancellationToken);
        yield return new ScreenSpecialistStreamEvent(TextDelta: text);
    }

    /// <summary>
    /// Parses a Responses JSON body: throws on a failed response, remembers its ID for the
    /// next turn and returns the trimmed, non-empty output text.
    /// </summary>
    private async Task<string> ReadJsonAnswerAsync(
        HttpResponseMessage response,
        string sessionId,
        string commandId,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        ThrowIfFailedResponse(root, sessionId, commandId);

        if (NonBlankString(root, "id") is { } responseId)
        {
            conversationStore.SetPreviousResponseId(sessionId, responseId);
        }

        var text = ExtractOutputText(root).Trim();
        if (text.Length == 0)
        {
            throw new InvalidDataException("The screen specialist returned an empty response.");
        }
        return text;
    }

    /// <summary>
    /// Translates the Responses server-sent events into text chunks and progress statuses,
    /// then remembers the completed response ID. Throws if no answer text was produced.
    /// </summary>
    private async IAsyncEnumerable<ScreenSpecialistStreamEvent> ReadEventStreamAsync(
        HttpResponseMessage response,
        string sessionId,
        string commandId,
        bool captureAuthorized,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var bodyStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(bodyStream, Encoding.UTF8);
        var state = new StreamState(captureAuthorized);

        await foreach (var sse in ReadServerSentEventsAsync(reader, cancellationToken))
        {
            foreach (var evt in InterpretEvent(sse, state, sessionId, commandId))
            {
                yield return evt;
            }
        }

        if (!string.IsNullOrWhiteSpace(state.CompletedResponseId))
        {
            conversationStore.SetPreviousResponseId(sessionId, state.CompletedResponseId);
        }

        if (!state.EmittedText)
        {
            throw new InvalidDataException("The screen specialist returned an empty response.");
        }
    }

    /// <summary>
    /// Splits an SSE body into events (optional <c>event:</c> name plus joined <c>data:</c>
    /// lines), dispatching on each blank line or end of stream and stopping at <c>[DONE]</c>.
    /// </summary>
    private static async IAsyncEnumerable<ServerSentEvent> ReadServerSentEventsAsync(
        StreamReader reader,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? eventName = null;
        var dataLines = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (string.IsNullOrEmpty(line))
            {
                if (dataLines.Length > 0)
                {
                    var rawData = dataLines.ToString().Trim();
                    dataLines.Clear();
                    if (rawData == "[DONE]")
                    {
                        yield break;
                    }
                    yield return new ServerSentEvent(eventName, rawData);
                }
                eventName = null;
                if (line is null)
                {
                    yield break;
                }
                continue;
            }
            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                eventName = line["event:".Length..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                AppendDataLine(dataLines, line);
            }
        }
    }

    private static void AppendDataLine(StringBuilder dataLines, string line)
    {
        if (dataLines.Length > 0)
        {
            dataLines.Append('\n');
        }
        dataLines.Append(line["data:".Length..].TrimStart());
    }

    /// <summary>
    /// Interprets one Responses event, using the payload's <c>type</c> when the SSE event
    /// has no name. Unknown event types are ignored.
    /// </summary>
    private IEnumerable<ScreenSpecialistStreamEvent> InterpretEvent(
        ServerSentEvent sse, StreamState state, string sessionId, string commandId)
    {
        using var document = JsonDocument.Parse(sse.Data);
        var payload = document.RootElement;
        var eventType = string.IsNullOrWhiteSpace(sse.Name)
            ? StringOrNull(payload, "type") ?? sse.Name
            : sse.Name;
        var updates = eventType switch
        {
            "response.output_item.added" => OnOutputItemAdded(state),
            "response.output_text.delta" => OnOutputTextDelta(payload, state),
            "response.completed" => OnCompleted(payload, state),
            "response.failed" => OnFailed(payload, sessionId, commandId),
            _ => [],
        };
        foreach (var update in updates)
        {
            yield return update;
        }
    }

    /// <summary>Reports once that the specialist has started producing output.</summary>
    private static IEnumerable<ScreenSpecialistStreamEvent> OnOutputItemAdded(StreamState state)
    {
        if (state.ReportedItemAdded)
        {
            yield break;
        }
        state.ReportedItemAdded = true;
        yield return new ScreenSpecialistStreamEvent(
            StatusUpdate: state.CaptureAuthorized
                ? "Screenshot captured — inspecting screen details…"
                : "Reviewing the earlier screen analysis…");
    }

    /// <summary>Yields a text chunk, preceded once by a "drafting" status.</summary>
    private static IEnumerable<ScreenSpecialistStreamEvent> OnOutputTextDelta(
        JsonElement payload, StreamState state)
    {
        var delta = StringOrNull(payload, "delta");
        if (string.IsNullOrEmpty(delta))
        {
            yield break;
        }
        if (!state.ReportedDrafting)
        {
            state.ReportedDrafting = true;
            yield return new ScreenSpecialistStreamEvent(
                StatusUpdate: "Drafting screen findings…");
        }
        state.EmittedText = true;
        yield return new ScreenSpecialistStreamEvent(TextDelta: delta);
    }

    /// <summary>
    /// Captures the completed response ID and, if no deltas were streamed, yields the full
    /// output text from the completed response.
    /// </summary>
    private static IEnumerable<ScreenSpecialistStreamEvent> OnCompleted(
        JsonElement payload, StreamState state)
    {
        if (!payload.TryGetProperty("response", out var completed) ||
            completed.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }
        if (NonBlankString(completed, "id") is { } responseId)
        {
            state.CompletedResponseId = responseId;
        }
        if (state.EmittedText)
        {
            yield break;
        }
        var finalText = ExtractOutputText(completed).Trim();
        if (finalText.Length > 0)
        {
            state.EmittedText = true;
            yield return new ScreenSpecialistStreamEvent(TextDelta: finalText);
        }
    }

    /// <summary>Logs and throws for a failed streamed response, with error details when present.</summary>
    private IEnumerable<ScreenSpecialistStreamEvent> OnFailed(
        JsonElement payload, string sessionId, string commandId)
    {
        if (payload.TryGetProperty("response", out var failed) &&
            failed.ValueKind == JsonValueKind.Object)
        {
            ThrowIfFailedResponse(failed, sessionId, commandId);
        }
        logger?.LogError(
            "screen_specialist_stream_failed session={Session} command={Command} code=unknown",
            sessionId, commandId);
        throw new InvalidDataException("The screen specialist failed to complete the response.");
    }

    /// <summary>
    /// Builds an authenticated Responses request carrying the support session, command and
    /// capture-consent flag as both metadata and headers.
    /// </summary>
    private async Task<HttpRequestMessage> CreateRequestAsync(
        string sessionId,
        string commandId,
        string input,
        bool captureAuthorized,
        bool stream,
        CancellationToken cancellationToken)
    {
        var baseUrl = settings.ScreenSpecialistUrl ??
            throw new InvalidOperationException("SCREEN_SPECIALIST_URL is not configured.");
        var token = await GetAccessTokenAsync(cancellationToken);

        var request = new HttpRequestMessage(HttpMethod.Post, ResponsesUri(baseUrl));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (stream)
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }
        request.Headers.Add("X-Support-Session-Id", sessionId);
        request.Headers.Add("X-Support-Command-Id", commandId);
        request.Headers.Add("X-Support-Capture-Authorized", captureAuthorized ? "true" : "false");
        request.Content = JsonContent.Create(
            BuildPayload(sessionId, commandId, input, captureAuthorized, stream));
        return request;
    }

    /// <summary>Uses the local service token when configured, otherwise an Entra token for Foundry.</summary>
    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken) =>
        settings.LocalServiceToken ??
        (await credential.GetTokenAsync(
            new TokenRequestContext(["https://ai.azure.com/.default"]),
            cancellationToken)).Token;

    /// <summary>Builds the Responses request body, continuing the session's previous response when known.</summary>
    private Dictionary<string, object?> BuildPayload(
        string sessionId, string commandId, string input, bool captureAuthorized, bool stream)
    {
        var payload = new Dictionary<string, object?>
        {
            ["input"] = input,
            ["stream"] = stream,
            ["metadata"] = new Dictionary<string, string>
            {
                ["support_session_id"] = sessionId,
                ["support_command_id"] = commandId,
                ["support_capture_authorized"] = captureAuthorized ? "true" : "false",
            },
        };
        if (conversationStore.TryGetPreviousResponseId(sessionId, out var previousId))
        {
            payload["previous_response_id"] = previousId;
        }
        return payload;
    }

    private static Uri ResponsesUri(Uri baseUrl) =>
        baseUrl.AbsolutePath.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : new Uri(baseUrl, "responses");

    /// <summary>Logs the HTTP outcome with correlation headers and throws <see cref="ModelException"/> on failure.</summary>
    private void EnsureSuccessResponse(HttpResponseMessage response)
    {
        logger?.LogInformation(
            "screen_specialist_http status={Status} agent_session={AgentSession} request_id={RequestId}",
            (int)response.StatusCode,
            Header(response, "x-agent-session-id"),
            Header(response, "x-request-id"));
        if (!response.IsSuccessStatusCode)
        {
            throw new ModelException(
                (int)response.StatusCode,
                response.Headers.TryGetValues("x-request-id", out var ids)
                    ? ids.FirstOrDefault()
                    : null);
        }
    }

    private static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() ?? "none" : "none";

    /// <summary>Logs and throws when a Responses payload has <c>status: failed</c>.</summary>
    private void ThrowIfFailedResponse(JsonElement root, string sessionId, string commandId)
    {
        if (!string.Equals(StringOrNull(root, "status"), "failed", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        var (errorCode, errorMessage) = ReadError(root);
        var responseId = StringOrNull(root, "id");

        logger?.LogError(
            "screen_specialist_failed session={Session} command={Command} code={Code} response={ResponseId} message={Message}",
            sessionId, commandId, errorCode ?? "unknown", responseId ?? "none",
            errorMessage is null ? "none" : errorMessage[..Math.Min(errorMessage.Length, 500)]);
        throw new InvalidDataException(
            $"The screen specialist response failed (code={errorCode ?? "unknown"}).");
    }

    private static (string? Code, string? Message) ReadError(JsonElement root) =>
        root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
            ? (StringOrNull(error, "code"), StringOrNull(error, "message"))
            : (null, null);

    /// <summary>Returns the named property when it is a JSON string, otherwise null.</summary>
    private static string? StringOrNull(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static string? NonBlankString(JsonElement element, string name) =>
        StringOrNull(element, name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    /// <summary>
    /// Extracts answer text from a Responses payload: <c>output_text</c> when present,
    /// otherwise the concatenated <c>output_text</c> parts of each output item.
    /// </summary>
    internal static string ExtractOutputText(JsonElement payload)
    {
        if (payload.TryGetProperty("output_text", out var direct) &&
            direct.ValueKind == JsonValueKind.String)
        {
            return direct.GetString()!;
        }
        if (!payload.TryGetProperty("output", out var output) ||
            output.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        var result = new StringBuilder();
        foreach (var item in output.EnumerateArray())
        {
            AppendOutputTextParts(item, result);
        }
        return result.ToString();
    }

    private static void AppendOutputTextParts(JsonElement item, StringBuilder result)
    {
        if (!item.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (var part in content.EnumerateArray())
        {
            if (part.TryGetProperty("type", out var type) &&
                type.GetString() == "output_text" &&
                part.TryGetProperty("text", out var value))
            {
                result.Append(value.GetString());
            }
        }
    }

    /// <summary>One raw server-sent event: its optional <c>event:</c> name and joined data.</summary>
    private sealed record ServerSentEvent(string? Name, string Data);

    /// <summary>Per-stream progress flags and the completed response ID.</summary>
    private sealed class StreamState(bool captureAuthorized)
    {
        public bool CaptureAuthorized { get; } = captureAuthorized;
        public bool EmittedText { get; set; }
        public bool ReportedItemAdded { get; set; }
        public bool ReportedDrafting { get; set; }
        public string? CompletedResponseId { get; set; }
    }
}
