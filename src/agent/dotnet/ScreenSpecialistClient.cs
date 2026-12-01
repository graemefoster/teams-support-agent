using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Azure.Core;

namespace TeamsSupport.Agent;

public sealed record ScreenSpecialistStreamEvent(
    string? TextDelta = null,
    string? StatusUpdate = null);

public interface IScreenSpecialistClient
{
    Task<string> InvokeAsync(
        string sessionId,
        string commandId,
        string input,
        bool captureAuthorized,
        CancellationToken cancellationToken = default);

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

public sealed class ScreenConversationStore
{
    private readonly ConcurrentDictionary<string, string> _previousResponseIds = new(StringComparer.Ordinal);

    public bool TryGetPreviousResponseId(string sessionId, out string previousResponseId) =>
        _previousResponseIds.TryGetValue(sessionId, out previousResponseId!);

    public void SetPreviousResponseId(string sessionId, string responseId) =>
        _previousResponseIds[sessionId] = responseId;

    // The broker persists the id; each turn starts from its value and hands the new one back.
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

    public string? End(string sessionId) =>
        _previousResponseIds.TryRemove(sessionId, out var responseId) ? responseId : null;
}

public sealed class ScreenSpecialistClient(
    HttpClient client,
    AgentSettings settings,
    TokenCredential credential,
    ScreenConversationStore conversationStore,
    ILogger<ScreenSpecialistClient>? logger = null) : IScreenSpecialistClient
{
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

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        ThrowIfFailedResponse(root, sessionId, commandId);

        if (root.TryGetProperty("id", out var idElement) &&
            idElement.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(idElement.GetString()))
        {
            conversationStore.SetPreviousResponseId(sessionId, idElement.GetString()!);
        }

        var text = ExtractOutputText(root).Trim();
        if (text.Length == 0)
        {
            throw new InvalidDataException("The screen specialist returned an empty response.");
        }
        return text;
    }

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
                : "Checking your previous screen context…");

        using var request = await CreateRequestAsync(
            sessionId, commandId, input, captureAuthorized, stream: true, cancellationToken);

        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureSuccessResponse(response);

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            await using var jsonStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(jsonStream, cancellationToken: cancellationToken);
            var root = document.RootElement;
            ThrowIfFailedResponse(root, sessionId, commandId);
            if (root.TryGetProperty("id", out var idElement) &&
                idElement.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(idElement.GetString()))
            {
                conversationStore.SetPreviousResponseId(sessionId, idElement.GetString()!);
            }
            var fallbackText = ExtractOutputText(root).Trim();
            if (fallbackText.Length == 0)
            {
                throw new InvalidDataException("The screen specialist returned an empty response.");
            }
            yield return new ScreenSpecialistStreamEvent(TextDelta: fallbackText);
            yield break;
        }

        await using var bodyStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(bodyStream, Encoding.UTF8);

        string? currentEvent = null;
        var dataLines = new StringBuilder();
        var emittedText = false;
        var reportedItemAdded = false;
        var reportedDrafting = false;
        string? completedResponseId = null;

        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            var isEof = line is null;

            if (isEof || line!.Length == 0)
            {
                if (dataLines.Length > 0)
                {
                    var rawData = dataLines.ToString().Trim();
                    dataLines.Clear();
                    var evtName = currentEvent;
                    currentEvent = null;

                    if (rawData == "[DONE]")
                    {
                        break;
                    }

                    using var doc = JsonDocument.Parse(rawData);
                    var payload = doc.RootElement;
                    var eventType = evtName;
                    if (string.IsNullOrWhiteSpace(eventType) &&
                        payload.TryGetProperty("type", out var typeProp) &&
                        typeProp.ValueKind == JsonValueKind.String)
                    {
                        eventType = typeProp.GetString();
                    }

                    switch (eventType)
                    {
                        case "response.output_item.added":
                            if (!reportedItemAdded)
                            {
                                reportedItemAdded = true;
                                yield return new ScreenSpecialistStreamEvent(
                                    StatusUpdate: captureAuthorized
                                        ? "Screenshot captured — inspecting screen details…"
                                        : "Reading previous screen context…");
                            }
                            break;

                        case "response.output_text.delta":
                            if (payload.TryGetProperty("delta", out var deltaProp) &&
                                deltaProp.ValueKind == JsonValueKind.String)
                            {
                                var delta = deltaProp.GetString();
                                if (!string.IsNullOrEmpty(delta))
                                {
                                    if (!reportedDrafting)
                                    {
                                        reportedDrafting = true;
                                        yield return new ScreenSpecialistStreamEvent(
                                            StatusUpdate: "Drafting screen findings…");
                                    }
                                    emittedText = true;
                                    yield return new ScreenSpecialistStreamEvent(TextDelta: delta);
                                }
                            }
                            break;

                        case "response.completed":
                            if (payload.TryGetProperty("response", out var completedObj) &&
                                completedObj.ValueKind == JsonValueKind.Object)
                            {
                                if (completedObj.TryGetProperty("id", out var respId) &&
                                    respId.ValueKind == JsonValueKind.String &&
                                    !string.IsNullOrWhiteSpace(respId.GetString()))
                                {
                                    completedResponseId = respId.GetString();
                                }

                                if (!emittedText)
                                {
                                    var finalText = ExtractOutputText(completedObj).Trim();
                                    if (finalText.Length > 0)
                                    {
                                        emittedText = true;
                                        yield return new ScreenSpecialistStreamEvent(TextDelta: finalText);
                                    }
                                }
                            }
                            break;

                        case "response.failed":
                            if (payload.TryGetProperty("response", out var failedObj) &&
                                failedObj.ValueKind == JsonValueKind.Object)
                            {
                                ThrowIfFailedResponse(failedObj, sessionId, commandId);
                            }
                            logger?.LogError(
                                "screen_specialist_stream_failed session={Session} command={Command} code=unknown",
                                sessionId, commandId);
                            throw new InvalidDataException("The screen specialist failed to complete the response.");
                    }
                }
                else
                {
                    currentEvent = null;
                }

                if (isEof)
                {
                    break;
                }
                continue;
            }

            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                currentEvent = line["event:".Length..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (dataLines.Length > 0)
                {
                    dataLines.Append('\n');
                }
                dataLines.Append(line["data:".Length..].TrimStart());
            }
        }

        if (!string.IsNullOrWhiteSpace(completedResponseId))
        {
            conversationStore.SetPreviousResponseId(sessionId, completedResponseId);
        }

        if (!emittedText)
        {
            throw new InvalidDataException("The screen specialist returned an empty response.");
        }
    }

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

        var token = settings.LocalServiceToken;
        if (token is null)
        {
            token = (await credential.GetTokenAsync(
                new TokenRequestContext(["https://ai.azure.com/.default"]),
                cancellationToken)).Token;
        }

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

        var requestUri = baseUrl.AbsolutePath.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : new Uri(baseUrl, "responses");
        var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (stream)
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }
        request.Headers.Add("X-Support-Session-Id", sessionId);
        request.Headers.Add("X-Support-Command-Id", commandId);
        request.Headers.Add("X-Support-Capture-Authorized", captureAuthorized ? "true" : "false");
        request.Content = JsonContent.Create(payload);
        return request;
    }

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

    private void ThrowIfFailedResponse(JsonElement root, string sessionId, string commandId)
    {
        if (root.TryGetProperty("status", out var statusProp) &&
            statusProp.ValueKind == JsonValueKind.String &&
            string.Equals(statusProp.GetString(), "failed", StringComparison.OrdinalIgnoreCase))
        {
            string? errorCode = null;
            string? errorMessage = null;
            if (root.TryGetProperty("error", out var errProp) &&
                errProp.ValueKind == JsonValueKind.Object)
            {
                if (errProp.TryGetProperty("code", out var codeProp) &&
                    codeProp.ValueKind == JsonValueKind.String)
                {
                    errorCode = codeProp.GetString();
                }
                if (errProp.TryGetProperty("message", out var messageProp) &&
                    messageProp.ValueKind == JsonValueKind.String)
                {
                    errorMessage = messageProp.GetString();
                }
            }
            var responseId = root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                ? idProp.GetString()
                : null;

            logger?.LogError(
                "screen_specialist_failed session={Session} command={Command} code={Code} response={ResponseId} message={Message}",
                sessionId, commandId, errorCode ?? "unknown", responseId ?? "none",
                errorMessage is null ? "none" : errorMessage[..Math.Min(errorMessage.Length, 500)]);
            throw new InvalidDataException(
                $"The screen specialist response failed (code={errorCode ?? "unknown"}).");
        }
    }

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
            if (!item.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.Array)
            {
                continue;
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
        return result.ToString();
    }
}
