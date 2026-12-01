using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace TeamsSupport.Web;

/// <summary>
/// Coordinates support sessions between the Teams orchestrator, the companion page and the
/// screen specialist: command queueing, sharing consent, capture relay and delivery fencing.
/// </summary>
public sealed class Broker(
    ISessionStore store,
    string tenantId,
    IScreenshotStore screenshots,
    TimeSpan? captureTimeout = null,
    ILogger<Broker>? logger = null)
{
    private readonly ILogger<Broker> _log = logger ?? NullLogger<Broker>.Instance;

    private sealed record CaptureWaiter(
        string SessionId,
        string CommandId,
        int Generation,
        TaskCompletionSource<ScreenshotAddress> Completion,
        CancellationTokenSource Timeout);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, CaptureWaiter> _waiters = [];
    private readonly HashSet<string> _uploading = [];
    private readonly TimeSpan _captureTimeout = captureTimeout ?? TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _changes = new();

    /// <summary>Returns the companion view of the owner's session, or 404 when none exists.</summary>
    public async Task<CompanionSession> SessionAsync(
        Owner owner, CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
            CompanionSession.From((await OwnedAsync(owner, cancellationToken)).Session),
            cancellationToken);

    /// <summary>
    /// Long-polls for work for the companion: returns at once when a capture is pending or the
    /// session differs from what the companion last saw (<paramref name="seen"/>; unknown values
    /// count as different), otherwise waits until the session changes or <paramref name="wait"/>
    /// elapses (returning null). The broker lock is not held while waiting.
    /// </summary>
    public async Task<CompanionSession?> WaitForCaptureRequestAsync(
        Owner owner, CompanionState seen, TimeSpan wait, CancellationToken cancellationToken = default)
    {
        var (current, changed) = await LockedAsync(async () =>
        {
            var session = (await OwnedAsync(owner, cancellationToken)).Session;
            return (CompanionSession.From(session), SessionChanged(session.Id));
        }, cancellationToken);
        if (current.PendingCapture is not null || !seen.Matches(current))
        {
            return current;
        }
        return await ChangedWithinAsync(changed, wait, cancellationToken)
            ? await SessionAsync(owner, cancellationToken)
            : null;
    }

    /// <summary>Returns the orchestrator's view of a session, including its transcript.</summary>
    public async Task<object> InternalSessionAsync(string id, CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var session = (await LoadAsync(id, cancellationToken)).Session;
            return new
            {
                session.Id,
                session.Status,
                session.Sharing,
                session.Generation,
                session.Events,
                busy = session.Commands.Any(command => command.Status is "queued" or "running"),
                pendingCapture = session.PendingCapture is null
                    ? null
                    : new { session.PendingCapture.Id, session.PendingCapture.Generation,
                        pageTextAllowed = session.PendingCapture.CommandId is not null },
                session.TenantId,
                session.UserId,
                session.ConversationReference,
            };
        }, cancellationToken);

    /// <summary>
    /// Binds a Teams message to the user's support session (creating it on first use) and
    /// queues it as a command. A repeated Teams activity returns the original command.
    /// </summary>
    public async Task<ConversationBinding> BindConversationAsync(
        string inputTenantId,
        string userId,
        JsonElement conversationReference,
        string activityId,
        string text,
        bool analyze,
        string? expectedSessionId,
        CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            if (inputTenantId != tenantId)
            {
                throw new ApiException(403, "forbidden", "Tenant is not allowed.");
            }

            var existing = await store.ByOwnerAsync(
                new Owner(inputTenantId, userId), cancellationToken);
            EnsureExpectedSession(existing, expectedSessionId, conversationReference);
            var value = existing ?? NewSession(inputTenantId, userId, conversationReference);
            var session = value.Session;
            var prior = session.Commands.FirstOrDefault(command =>
                command.Origin == "teams" && command.RequestId == activityId);
            if (prior is not null)
            {
                return new ConversationBinding(session.Id, prior.Id, Duplicate: true);
            }

            session.ConversationReference = conversationReference.Clone();
            var command = Enqueue(session, text, analyze, activityId);
            _log.LogInformation(
                "session_bind session={Session} command={Command} analyze={Analyze} fresh={Fresh} sharing={Sharing}",
                session.Id, command.Id, analyze, existing is null, session.Sharing);
            await SaveOrCreateAsync(value, existing is null, cancellationToken);
            return new ConversationBinding(session.Id, command.Id, Duplicate: false);
        }, cancellationToken);

    /// <summary>Turns sharing on or off; stopping cancels screen analysis and deletes captured frames.</summary>
    public async Task<CompanionSession> SharingAsync(
        Owner owner, bool sharing, CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var value = await OwnedAsync(owner, cancellationToken);
            var session = value.Session;
            _log.LogInformation(
                "sharing_changed session={Session} sharing={Sharing} generation={Generation} pending_capture={Pending}",
                session.Id, sharing, session.Generation, session.PendingCapture?.Id);
            session.Sharing = sharing;
            CaptureWaiter? waiter = null;
            if (!sharing)
            {
                session.Generation++;
                var canceled = false;
                foreach (var command in session.Commands.Where(command =>
                             command.Analyze &&
                             (command.Status is "queued" or "running" ||
                              command.Status == "done" && command.Delivery != "sent")))
                {
                    command.Status = "canceled";
                    canceled = true;
                }
                if (canceled)
                {
                    AddEvent(session, "system",
                        "Screen analysis canceled because sharing stopped.", "agent");
                }
                if (session.PendingCapture is not null)
                {
                    _waiters.Remove(session.PendingCapture.Id, out waiter);
                    session.PendingCapture = null;
                }
            }
            await store.SaveAsync(value, cancellationToken);
            NotifySessionChanged(session.Id);
            waiter?.Timeout.Cancel();
            waiter?.Completion.TrySetException(
                ApiException.Conflict("Sharing stopped. Capture canceled."));
            if (!sharing)
            {
                await screenshots.DeleteSessionAsync(
                    owner with { SessionId = session.Id }, cancellationToken);
            }
            return CompanionSession.From(session);
        }, cancellationToken);

    public async Task<object> GetCommandAsync(
        string id, string commandId, CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var session = (await LoadAsync(id, cancellationToken)).Session;
            return CommandDetails(session, FindCommand(session, commandId));
        }, cancellationToken);

    public async Task<object> ClaimAsync(
        string id, string commandId, CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var value = await LoadAsync(id, cancellationToken);
            var command = FindCommand(value.Session, commandId);
            if (command.Status != "queued")
            {
                throw ApiException.Conflict(
                    "This command has already been claimed or canceled.");
            }
            if (value.Session.Commands.Any(item => item.Status == "running"))
            {
                throw ApiException.Conflict("Another command is running.");
            }
            command.Status = "running";
            _log.LogInformation("command_claimed session={Session} command={Command} analyze={Analyze}",
                id, commandId, command.Analyze);
            if (command.Analyze)
            {
                ValidateRunning(value.Session, command);
            }
            await store.SaveAsync(value, cancellationToken);
            return CommandDetails(value.Session, command);
        }, cancellationToken);

    public async Task CompleteAsync(
        string id,
        string commandId,
        string text,
        string? specialistResponseId = null,
        CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var value = await LoadAsync(id, cancellationToken);
            var command = FindCommand(value.Session, commandId);
            ValidateRunning(value.Session, command);
            command.Status = "done";
            if (specialistResponseId is not null)
            {
                value.Session.SpecialistResponseId = specialistResponseId;
            }
            _log.LogInformation("command_completed session={Session} command={Command} chars={Chars}",
                id, commandId, text.Length);
            AddEvent(value.Session, "assistant", text, "agent");
            TrimSession(value.Session, 1024);
            SessionStore.AssertSize(value.Session, 1024);
            var waiter = RemovePendingWaiter(value.Session);
            await store.SaveAsync(value, cancellationToken);
            NotifySessionChanged(id);
            waiter?.Timeout.Cancel();
            waiter?.Completion.TrySetException(
                ApiException.Conflict("Command completed."));
            await screenshots.DeleteSessionAsync(
                new Owner(value.Session.TenantId, value.Session.UserId, id), cancellationToken);
        }, cancellationToken);

    public async Task FailAsync(
        string id,
        string commandId,
        string message,
        CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var value = await LoadAsync(id, cancellationToken);
            var command = FindCommand(value.Session, commandId);
            if (command.Status is not ("queued" or "running"))
            {
                throw ApiException.Conflict("This command is no longer active.");
            }
            command.Status = "failed";
            _log.LogWarning("command_failed session={Session} command={Command} message={Message}",
                id, commandId, message);
            AddEvent(value.Session, "system", message, "agent");
            TrimSession(value.Session, 1024);
            var waiter = RemovePendingWaiter(value.Session);
            await store.SaveAsync(value, cancellationToken);
            NotifySessionChanged(id);
            waiter?.Timeout.Cancel();
            waiter?.Completion.TrySetException(
                ApiException.Conflict("Command failed."));
            await screenshots.DeleteSessionAsync(
                new Owner(value.Session.TenantId, value.Session.UserId, id), cancellationToken);
        }, cancellationToken);

    public async Task DeliveryAsync(
        string id,
        string commandId,
        string status,
        CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var value = await LoadAsync(id, cancellationToken);
            var command = FindCommand(value.Session, commandId);
            if (command.Analyze && command.Generation != value.Session.Generation &&
                command.Delivery != "sent")
            {
                throw ApiException.Conflict(
                    "Screen analysis was canceled before delivery.");
            }
            if (command.Status is not ("done" or "failed"))
            {
                throw ApiException.Conflict("The command has not completed.");
            }
            if (command.Delivery == "sent" && status != "sent")
            {
                throw ApiException.Conflict("Delivery was already acknowledged.");
            }
            if (command.Delivery == status)
            {
                return;
            }
            command.Delivery = status;
            _log.LogInformation("command_delivery session={Session} command={Command} status={Status}",
                id, commandId, status);
            if (status is "failed" or "uncertain")
            {
                AddEvent(value.Session, "system",
                    status == "failed"
                        ? "The response could not be delivered to Teams."
                        : "Teams delivery could not be confirmed. Check Teams before retrying.",
                    "agent");
            }
            await store.SaveAsync(value, cancellationToken);
        }, cancellationToken);

    public async Task UploadAsync(
        Owner owner,
        string captureId,
        int generation,
        byte[] bytes,
        string contentType,
        CancellationToken cancellationToken = default,
        string? pageText = null,
        byte[]? overview = null)
    {
        _log.LogInformation(
            "frame_received capture={Capture} generation={Generation} bytes={Bytes} type={Type} page_text_chars={PageText} overview_bytes={Overview}",
            captureId, generation, bytes.Length, contentType, pageText?.Length, overview?.Length);
        if (pageText is { Length: > 20000 })
        {
            throw ApiException.Invalid("Page text must be at most 20,000 characters.");
        }
        if (bytes.Length is 0 or > 4 * 1024 * 1024)
        {
            throw new ApiException(413, "image_too_large",
                "The frame must be at most 4 MiB.");
        }
        if (contentType is not ("image/jpeg" or "image/png"))
        {
            throw ApiException.Invalid("Only JPEG and PNG frames are accepted.");
        }
        if (overview is not null && (pageText is null || overview.Length is 0 or > 4 * 1024 * 1024))
        {
            throw ApiException.Invalid("An overview requires a bounded page analysis.");
        }

        await LockedAsync(async () =>
        {
            var session = (await OwnedAsync(owner, cancellationToken)).Session;
            if (!_waiters.TryGetValue(captureId, out var waiter) ||
                waiter.SessionId != session.Id ||
                session.PendingCapture?.Id != captureId)
            {
                throw ApiException.Missing();
            }
            if (!session.Sharing || generation != session.Generation ||
                generation != waiter.Generation)
            {
                throw ApiException.Conflict(
                    "Capture generation is no longer valid.");
            }
            if (pageText is not null && waiter.CommandId is null)
            {
                throw ApiException.Invalid(
                    "Page text requires an explicit analysis request.");
            }
            if (_uploading.Contains(captureId) || _uploading.Count >= 8)
            {
                throw new ApiException(429, "capture_busy",
                    "A frame upload is already being processed. Try again.");
            }
            _uploading.Add(captureId);
        }, cancellationToken);

        try
        {
            foreach (var image in overview is null ? new[] { bytes } : new[] { bytes, overview })
            {
                try
                {
                    using var data = SKData.CreateCopy(image);
                    using var codec = SKCodec.Create(data);
                    var expected = contentType == "image/png"
                        ? SKEncodedImageFormat.Png
                        : SKEncodedImageFormat.Jpeg;
                    if (codec is null ||
                        Math.Max(codec.Info.Width, codec.Info.Height) > 1920 ||
                        codec.Info.Width < 1 || codec.Info.Height < 1 ||
                        codec.EncodedFormat != expected)
                    {
                        throw new InvalidDataException();
                    }
                }
                catch (Exception error) when (error is InvalidDataException or ArgumentException)
                {
                    throw ApiException.Invalid(
                        "Each frame must be a valid JPEG or PNG with longest edge at most 1920 pixels.");
                }
            }

            await LockedAsync(async () =>
            {
                var value = await OwnedAsync(owner, cancellationToken);
                var session = value.Session;
                if (!_waiters.TryGetValue(captureId, out var waiter) ||
                    waiter.SessionId != session.Id ||
                    session.PendingCapture?.Id != captureId)
                {
                    throw ApiException.Missing();
                }
                if (!session.Sharing || generation != session.Generation ||
                    generation != waiter.Generation)
                {
                    throw ApiException.Conflict(
                        "Capture generation is no longer valid.");
                }
                ValidateRunning(session,
                    FindCommand(session, waiter.CommandId));
                var address = new ScreenshotAddress(
                    owner with { SessionId = session.Id },
                    waiter.CommandId, generation, captureId);
                await screenshots.SaveAsync(
                    address, new Frame(bytes, contentType, pageText, overview), cancellationToken);
                session.PendingCapture = null;
                await store.SaveAsync(value, cancellationToken);
                NotifySessionChanged(session.Id);
                _log.LogInformation("frame_stored session={Session} capture={Capture} command={Command}",
                    session.Id, captureId, waiter.CommandId);
                _waiters.Remove(captureId);
                waiter.Timeout.Cancel();
                waiter.Completion.TrySetResult(address);
            }, cancellationToken);
        }
        finally
        {
            await LockedAsync(() => _uploading.Remove(captureId),
                CancellationToken.None);
        }
    }

    /// <summary>Deletes the owner's session and its frames, and releases any waiting capture.</summary>
    public async Task EndAsync(
        Owner owner, CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var value = await OwnedAsync(owner, cancellationToken);
            await store.DeleteAsync(value, cancellationToken);
            NotifySessionChanged(value.Session.Id);
            var waiter = RemovePendingWaiter(value.Session);
            waiter?.Timeout.Cancel();
            waiter?.Completion.TrySetException(ApiException.Missing());
            await screenshots.DeleteSessionAsync(
                owner with { SessionId = value.Session.Id }, cancellationToken);
        }, cancellationToken);

    public async Task RecoverAsync(CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            await foreach (var value in store.AllAsync(cancellationToken))
            {
                var session = value.Session;
                session.Generation++;
                session.Sharing = false;
                session.PendingCapture = null;
                foreach (var command in session.Commands)
                {
                    if (command.Status is "running" or "queued")
                    {
                        command.Status = "failed";
                    }
                    if (command.Analyze && command.Status == "done" &&
                        command.Delivery != "sent")
                    {
                        command.Status = "canceled";
                    }
                    if (command.Status == "done" && command.Delivery == "pending")
                    {
                        command.Delivery = "uncertain";
                    }
                }
                AddEvent(session, "system",
                    "The broker restarted. Sharing stopped; interrupted requests were canceled. Retry if needed.",
                    "agent");
                try
                {
                    await store.SaveAsync(value, cancellationToken);
                }
                catch (ApiException error) when (error.Code == "session_full")
                {
                    session.Events.RemoveAt(session.Events.Count - 1);
                    await store.SaveAsync(value, cancellationToken);
                }
                NotifySessionChanged(session.Id);
            }
        }, cancellationToken);

    public async Task<CapturedFrame> CaptureAsync(
        string id, string commandId, CancellationToken cancellationToken = default)
    {
        var completion = await LockedAsync(async () =>
        {
            var value = await LoadAsync(id, cancellationToken);
            var session = value.Session;
            var command = FindCommand(session, commandId);
            ValidateRunning(session, command);
            if (!command.Analyze)
            {
                throw ApiException.Conflict(
                    "An explicitly requested analysis is required.");
            }
            if (!session.Sharing)
            {
                _log.LogWarning(
                    "capture_rejected session={Session} command={Command} sharing={Sharing}",
                    id, commandId, session.Sharing);
                throw ApiException.Conflict("Active sharing is required.");
            }
            if (session.PendingCapture is not null)
            {
                throw ApiException.Conflict("A capture is already pending.");
            }

            var captureId = Guid.NewGuid().ToString();
            session.PendingCapture =
                new PendingCapture(captureId, session.Generation, commandId);
            await store.SaveAsync(value, cancellationToken);
            NotifySessionChanged(id);
            var source = new TaskCompletionSource<ScreenshotAddress>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var timeout = new CancellationTokenSource();
            _waiters[captureId] = new CaptureWaiter(
                id, commandId, session.Generation, source, timeout);
            _ = ExpireCaptureAsync(captureId, timeout.Token);
            _log.LogInformation(
                "capture_requested session={Session} command={Command} capture={Capture} generation={Generation} timeout_s={Timeout}",
                id, commandId, captureId, session.Generation, _captureTimeout.TotalSeconds);
            return source.Task;
        }, cancellationToken);

        var address = await completion.WaitAsync(cancellationToken);
        var frame = await screenshots.ReadAsync(address, cancellationToken);
        await LockedAsync(async () =>
        {
            var current = (await LoadAsync(id, cancellationToken)).Session;
            ValidateRunning(current, FindCommand(current, commandId));
        }, cancellationToken);
        return new CapturedFrame(
            address.CaptureId, frame.Bytes, frame.Type, frame.PageText, frame.Overview);
    }

    public async Task AcknowledgeCaptureAsync(
        string id, string commandId, string captureId,
        CancellationToken cancellationToken = default)
    {
        var address = await LockedAsync(async () =>
        {
            var session = (await LoadAsync(id, cancellationToken)).Session;
            var command = FindCommand(session, commandId);
            return new ScreenshotAddress(
                new Owner(session.TenantId, session.UserId, session.Id),
                commandId, command.Generation, captureId);
        }, cancellationToken);
        await screenshots.DeleteAsync(address, cancellationToken);
    }

    private async Task ExpireCaptureAsync(string captureId, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(_captureTimeout, cancellationToken);
            await LockedAsync(async () =>
            {
                if (!_waiters.Remove(captureId, out var waiter))
                {
                    return;
                }
                _log.LogWarning(
                    "capture_timeout session={Session} command={Command} capture={Capture} — no frame from the companion",
                    waiter.SessionId, waiter.CommandId, captureId);
                waiter.Completion.TrySetException(new ApiException(
                    408, "capture_timeout",
                    "No frame arrived. Keep the companion open and try again."));
                var current = await store.GetAsync(waiter.SessionId);
                if (current?.Session.PendingCapture?.Id == captureId)
                {
                    current.Session.PendingCapture = null;
                    await store.SaveAsync(current);
                    NotifySessionChanged(waiter.SessionId);
                }
            }, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private Command Enqueue(
        SupportSession session, string text, bool analyze, string requestId)
    {
        if (session.Commands.Any(command =>
                command.Status is "queued" or "running"))
        {
            throw ApiException.Conflict(
                "Please wait for the current command to finish.");
        }
        if (analyze && !session.Sharing)
        {
            throw ApiException.Conflict(
                "Start Sharing before requesting screen analysis.");
        }
        var command = new Command
        {
            Id = Guid.NewGuid().ToString(),
            RequestId = requestId,
            Text = text,
            Analyze = analyze,
            Generation = session.Generation,
        };
        session.Commands.Add(command);
        AddEvent(session, "user", text, "teams");
        TrimSession(session, 12 * 1024);
        SessionStore.AssertSize(session, 12 * 1024);
        return command;
    }

    private static void TrimSession(SupportSession session, int reserve)
    {
        const int maxEvents = 20;
        const int maxTerminalCommands = 10;

        if (session.Events.Count > maxEvents)
        {
            session.Events.RemoveRange(0, session.Events.Count - maxEvents);
        }

        TrimTerminalCommands(session, maxTerminalCommands);

        while (EstimatedSessionBytes(session) + reserve > SessionStore.MaxSessionBytes)
        {
            var trimmed = false;
            if (session.Events.Count > 2)
            {
                session.Events.RemoveAt(0);
                trimmed = true;
            }
            var oldestTerminalIndex = session.Commands.FindIndex(
                c => c.Status is not ("queued" or "running"));
            if (oldestTerminalIndex >= 0)
            {
                session.Commands.RemoveAt(oldestTerminalIndex);
                trimmed = true;
            }
            if (!trimmed)
            {
                break;
            }
        }
    }

    private static void TrimTerminalCommands(SupportSession session, int maxTerminalCommands)
    {
        var terminalCount = session.Commands.Count(c => c.Status is not ("queued" or "running"));
        var toRemove = terminalCount - maxTerminalCommands;
        for (var i = 0; i < session.Commands.Count && toRemove > 0;)
        {
            if (session.Commands[i].Status is not ("queued" or "running"))
            {
                session.Commands.RemoveAt(i);
                toRemove--;
            }
            else
            {
                i++;
            }
        }
    }

    private static int EstimatedSessionBytes(SupportSession session)
    {
        var json = JsonSerializer.Serialize(session, JsonDefaults.Options);
        return Math.Max(Encoding.UTF8.GetByteCount(json), json.Length * 2);
    }

    private static object CommandDetails(SupportSession session, Command command) =>
        new
        {
            sessionId = session.Id,
            commandId = command.Id,
            command.Text,
            command.Analyze,
            command.Origin,
            session.UserId,
            session.TenantId,
            session.ConversationReference,
            history = session.Events,
            session.SpecialistResponseId,
            command.Generation,
            currentGeneration = session.Generation,
            command.Status,
            command.Delivery,
        };

    private static Command FindCommand(SupportSession session, string id) =>
        session.Commands.FirstOrDefault(command => command.Id == id) ??
        throw ApiException.Missing();

    private static void ValidateRunning(
        SupportSession session, Command command)
    {
        if (command.Status != "running")
        {
            throw ApiException.Conflict("This command is not running.");
        }
        if (command.Analyze &&
            (command.Generation != session.Generation || !session.Sharing))
        {
            throw ApiException.Conflict(
                "Screen analysis was canceled. Start Sharing and try again.");
        }
    }

    private CaptureWaiter? RemovePendingWaiter(SupportSession session)
    {
        var pending = session.PendingCapture;
        session.PendingCapture = null;
        return pending is not null && _waiters.Remove(pending.Id, out var waiter)
            ? waiter
            : null;
    }

    private async Task<StoredSession> LoadAsync(
        string id, CancellationToken cancellationToken) =>
        await store.GetAsync(id, cancellationToken) ??
        throw ApiException.Missing();

    /// <summary>Resolves the session strictly by its authenticated owner (tenant and user).</summary>
    private async Task<StoredSession> OwnedAsync(
        Owner owner, CancellationToken cancellationToken) =>
        await store.ByOwnerAsync(owner, cancellationToken) ??
        throw ApiException.Missing();

    /// <summary>Rejects a card action whose session no longer matches the active conversation.</summary>
    private static void EnsureExpectedSession(
        StoredSession? existing, string? expectedSessionId, JsonElement conversationReference)
    {
        if (expectedSessionId is not null &&
            (existing is null || existing.Session.Id != expectedSessionId ||
             !JsonElement.DeepEquals(existing.Session.ConversationReference, conversationReference)))
        {
            throw ApiException.Conflict(
                "This card no longer matches the active conversation. Send /share for a fresh card.");
        }
    }

    /// <summary>Creates an unsaved session for a user's first Teams message.</summary>
    private static StoredSession NewSession(
        string sessionTenantId, string userId, JsonElement conversationReference) =>
        new(new SupportSession
        {
            Id = Guid.NewGuid().ToString(),
            TenantId = sessionTenantId,
            UserId = userId,
            ConversationReference = conversationReference.Clone(),
        }, "");

    /// <summary>Inserts a new session or replaces an existing one under optimistic concurrency.</summary>
    private Task SaveOrCreateAsync(
        StoredSession value, bool fresh, CancellationToken cancellationToken) =>
        fresh
            ? store.CreateAsync(value.Session, cancellationToken)
            : store.SaveAsync(value, cancellationToken);

    /// <summary>Returns a task that completes the next time the session's companion-visible state changes.</summary>
    private Task SessionChanged(string sessionId) =>
        _changes.GetOrAdd(sessionId, _ =>
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    /// <summary>Wakes every companion long poll waiting on the session.</summary>
    private void NotifySessionChanged(string sessionId)
    {
        if (_changes.TryRemove(sessionId, out var signal))
        {
            signal.TrySetResult();
        }
    }

    /// <summary>Waits for a change signal; false when the wait elapses first.</summary>
    private static async Task<bool> ChangedWithinAsync(
        Task changed, TimeSpan wait, CancellationToken cancellationToken)
    {
        try
        {
            await changed.WaitAsync(wait, cancellationToken);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private static void AddEvent(
        SupportSession session, string role, string text, string source) =>
        session.Events.Add(new SessionEvent(
            Guid.NewGuid().ToString(), role, text, source, DateTimeOffset.UtcNow));

    private async Task<T> LockedAsync<T>(
        Func<Task<T>> action, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task LockedAsync(
        Func<Task> action, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await action();
        }
        finally
        {
            _gate.Release();
        }
    }

    private Task<T> LockedAsync<T>(
        Func<T> action, CancellationToken cancellationToken) =>
        LockedAsync(() => Task.FromResult(action()), cancellationToken);

    private Task LockedAsync(
        Action action, CancellationToken cancellationToken) =>
        LockedAsync(() =>
        {
            action();
            return Task.CompletedTask;
        }, cancellationToken);
}
