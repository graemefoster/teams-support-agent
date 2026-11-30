using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace TeamsSupport.Web;

public sealed class Broker(
    ISessionStore store,
    string tenantId,
    TimeSpan? captureTimeout = null)
{
    private sealed record CaptureWaiter(
        string SessionId,
        string? CommandId,
        int Generation,
        TaskCompletionSource<Frame> Completion,
        CancellationTokenSource Timeout);

    private sealed record PostedFrame(Frame Frame, string SessionId, DateTimeOffset Expires);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, CaptureWaiter> _waiters = [];
    private readonly HashSet<string> _uploading = [];
    private readonly Dictionary<string, PostedFrame> _postedFrames = [];
    private readonly TimeSpan _captureTimeout = captureTimeout ?? TimeSpan.FromSeconds(30);

    public static object PublicSession(SupportSession session) => new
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
        session.GraphPostRequest,
        session.GraphPostError,
    };

    public async Task<object> SessionAsync(Owner owner, CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var value = await OwnedAsync(owner, cancellationToken: cancellationToken);
            await ExpireGraphPostAsync(value, cancellationToken);
            return PublicSession(value.Session);
        }, cancellationToken);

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
                session.GraphPostRequest,
                session.GraphPostError,
                session.TenantId,
                session.UserId,
                session.ConversationReference,
            };
        }, cancellationToken);

    public async Task<object> BindConversationAsync(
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

            var owner = new Owner(inputTenantId, userId);
            var value = await store.ByOwnerAsync(owner, cancellationToken);
            if (expectedSessionId is not null &&
                (value is null || value.Session.Id != expectedSessionId ||
                 !JsonElement.DeepEquals(
                     value.Session.ConversationReference, conversationReference)))
            {
                throw ApiException.Conflict(
                    "This card no longer matches the active conversation. Send /share for a fresh card.");
            }

            var fresh = value is null;
            value ??= new StoredSession(new SupportSession
            {
                Id = Guid.NewGuid().ToString(),
                TenantId = inputTenantId,
                UserId = userId,
                ConversationReference = conversationReference.Clone(),
            }, "");

            var session = value.Session;
            var prior = session.Commands.FirstOrDefault(command =>
                command.Origin == "teams" && command.RequestId == activityId);
            if (prior is not null)
            {
                return new
                {
                    sessionId = session.Id,
                    pairingCode = "",
                    commandId = prior.Id,
                    duplicate = true,
                };
            }

            session.ConversationReference = conversationReference.Clone();
            var pairingCode =
                $"{session.Id}.{Base64Url(RandomNumberGenerator.GetBytes(24))}";
            session.PairingHash = Convert.ToHexStringLower(
                SHA256.HashData(Encoding.UTF8.GetBytes(pairingCode)));
            session.PairingExpires = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds();
            var command = Enqueue(session, text, analyze, activityId);
            if (fresh)
            {
                await store.CreateAsync(session, cancellationToken);
            }
            else
            {
                await store.SaveAsync(value, cancellationToken);
            }
            return new
            {
                sessionId = session.Id,
                pairingCode,
                commandId = command.Id,
                duplicate = false,
            };
        }, cancellationToken);

    public async Task<object> PairAsync(
        Owner owner, string code, CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
            PublicSession((await RedeemPairAsync(code, owner, cancellationToken)).Session),
            cancellationToken);

    public async Task<(Owner Owner, object Session)> RedeemAsync(
        string code, Owner? owner, CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var value = await RedeemPairAsync(code, owner, cancellationToken);
            var boundOwner = new Owner(
                value.Session.TenantId, value.Session.UserId, value.Session.Id);
            return (boundOwner, PublicSession(value.Session));
        }, cancellationToken);

    public async Task<object> HandoffAsync(
        Owner owner, CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var value = await OwnedAsync(owner, paired: false, cancellationToken);
            var code =
                $"{value.Session.Id}.{Base64Url(RandomNumberGenerator.GetBytes(24))}";
            value.Session.PairingHash = Convert.ToHexStringLower(
                SHA256.HashData(Encoding.UTF8.GetBytes(code)));
            value.Session.PairingExpires =
                DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds();
            await store.SaveAsync(value, cancellationToken);
            return new { pairingCode = code };
        }, cancellationToken);

    public async Task<object> RequestGraphPostAsync(
        Owner owner, CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var value = await OwnedAsync(owner, cancellationToken: cancellationToken);
            if (await ExpireGraphPostAsync(value, cancellationToken))
            {
                value = await OwnedAsync(owner, cancellationToken: cancellationToken);
            }
            if (!value.Session.Sharing)
            {
                throw ApiException.Conflict("Start Sharing before posting a screenshot.");
            }
            if (value.Session.GraphPostRequest is not null ||
                value.Session.PendingCapture is not null)
            {
                throw ApiException.Conflict("A screenshot request is already active.");
            }

            value.Session.GraphPostError = null;
            value.Session.GraphPostRequest = new GraphPostRequest
            {
                Id = Guid.NewGuid().ToString(),
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
                Generation = value.Session.Generation,
            };
            await store.SaveAsync(value, cancellationToken);
            return PublicSession(value.Session);
        }, cancellationToken);

    public async Task<Owner> ClaimGraphPostAsync(
        Owner owner, string requestId, CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var value = await OwnedAsync(owner, cancellationToken: cancellationToken);
            if (await ExpireGraphPostAsync(value, cancellationToken))
            {
                throw new ApiException(410, "screenshot_expired",
                    value.Session.GraphPostError!);
            }
            if (value.Session.GraphPostRequest?.Id != requestId ||
                value.Session.GraphPostRequest.Status != "pending")
            {
                throw ApiException.Conflict(
                    "This screenshot request is no longer pending.");
            }
            if (!value.Session.Sharing ||
                value.Session.GraphPostRequest.Generation != value.Session.Generation)
            {
                throw ApiException.Conflict(
                    "Sharing stopped. Request a new screenshot.");
            }

            value.Session.GraphPostRequest.Status = "processing";
            await store.SaveAsync(value, cancellationToken);
            return owner with { SessionId = value.Session.Id };
        }, cancellationToken);

    public async Task CheckGraphPostAsync(
        Owner owner, string requestId, CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var session = (await OwnedAsync(owner,
                cancellationToken: cancellationToken)).Session;
            if (!session.Sharing || session.GraphPostRequest?.Id != requestId ||
                session.GraphPostRequest.Status != "processing" ||
                session.GraphPostRequest.Generation != session.Generation)
            {
                throw ApiException.Conflict(
                    "Screenshot posting was canceled. Request a new screenshot.");
            }
        }, cancellationToken);

    public async Task<object> FinishGraphPostAsync(
        Owner owner, string requestId, CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var value = await OwnedAsync(owner, cancellationToken: cancellationToken);
            if (value.Session.GraphPostRequest?.Id != requestId)
            {
                throw ApiException.Missing();
            }
            value.Session.GraphPostRequest = null;
            await store.SaveAsync(value, cancellationToken);
            return PublicSession(value.Session);
        }, cancellationToken);

    public async Task<object> CancelGraphPostAsync(
        Owner owner,
        string requestId,
        string message = "Screenshot request canceled.",
        CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var value = await OwnedAsync(owner, cancellationToken: cancellationToken);
            if (value.Session.GraphPostRequest?.Id != requestId)
            {
                return PublicSession(value.Session);
            }
            value.Session.GraphPostRequest = null;
            value.Session.GraphPostError = message;
            await store.SaveAsync(value, cancellationToken);
            return PublicSession(value.Session);
        }, cancellationToken);

    public async Task RememberPostedFrameAsync(
        Owner owner,
        string messageId,
        Frame frame,
        CancellationToken cancellationToken = default)
    {
        if (messageId.Length is < 1 or > 256 ||
            messageId.Any(character =>
                !(char.IsAsciiLetterOrDigit(character) || "._:@~-".Contains(character))))
        {
            throw ApiException.Invalid(
                "Microsoft Graph returned an invalid message ID.");
        }

        await LockedAsync(async () =>
        {
            var value = await OwnedAsync(owner, cancellationToken: cancellationToken);
            RemoveExpiredPostedFrames();
            while (_postedFrames.Count >= 16)
            {
                _postedFrames.Remove(_postedFrames.Keys.First());
            }
            _postedFrames[messageId] = new PostedFrame(
                new Frame(frame.Bytes.ToArray(), frame.Type),
                value.Session.Id,
                DateTimeOffset.UtcNow.AddMinutes(2));
        }, cancellationToken);
    }

    public async Task<Frame> ClaimPostedFrameAsync(
        string messageId, CancellationToken cancellationToken = default) =>
        await LockedAsync(() =>
        {
            RemoveExpiredPostedFrames();
            if (!_postedFrames.Remove(messageId, out var posted))
            {
                throw ApiException.Missing();
            }
            return posted.Frame;
        }, cancellationToken);

    public async Task<object> SharingAsync(
        Owner owner, bool sharing, CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var value = await OwnedAsync(owner, cancellationToken: cancellationToken);
            var session = value.Session;
            session.Sharing = sharing;
            CaptureWaiter? waiter = null;
            if (sharing)
            {
                session.GraphPostError = null;
            }
            else
            {
                session.Generation++;
                if (session.GraphPostRequest is not null)
                {
                    session.GraphPostRequest = null;
                    session.GraphPostError =
                        "Screenshot request canceled because sharing stopped.";
                }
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
            waiter?.Timeout.Cancel();
            waiter?.Completion.TrySetException(
                ApiException.Conflict("Sharing stopped. Capture canceled."));
            return PublicSession(session);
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
        CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var value = await LoadAsync(id, cancellationToken);
            var command = FindCommand(value.Session, commandId);
            ValidateRunning(value.Session, command);
            command.Status = "done";
            AddEvent(value.Session, "assistant", text, "agent");
            SessionStore.AssertSize(value.Session, 1024);
            var waiter = RemovePendingWaiter(value.Session);
            await store.SaveAsync(value, cancellationToken);
            waiter?.Timeout.Cancel();
            waiter?.Completion.TrySetException(
                ApiException.Conflict("Command completed."));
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
            AddEvent(value.Session, "system", message, "agent");
            var waiter = RemovePendingWaiter(value.Session);
            await store.SaveAsync(value, cancellationToken);
            waiter?.Timeout.Cancel();
            waiter?.Completion.TrySetException(
                ApiException.Conflict("Command failed."));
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

    public Task<Frame> CaptureAsync(
        string id, string commandId, CancellationToken cancellationToken = default) =>
        CaptureForAsync(id, commandId, cancellationToken);

    public async Task<Frame> SnapshotAsync(
        Owner owner, CancellationToken cancellationToken = default)
    {
        var id = await LockedAsync(async () =>
            (await OwnedAsync(owner, cancellationToken: cancellationToken)).Session.Id,
            cancellationToken);
        return await CaptureForAsync(id, null, cancellationToken);
    }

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
            var session = (await OwnedAsync(owner,
                cancellationToken: cancellationToken)).Session;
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
                var value = await OwnedAsync(owner,
                    cancellationToken: cancellationToken);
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
                if (waiter.CommandId is not null)
                {
                    ValidateRunning(session,
                        FindCommand(session, waiter.CommandId));
                }
                session.PendingCapture = null;
                await store.SaveAsync(value, cancellationToken);
                _waiters.Remove(captureId);
                waiter.Timeout.Cancel();
                waiter.Completion.TrySetResult(new Frame(bytes, contentType, pageText, overview));
            }, cancellationToken);
        }
        finally
        {
            await LockedAsync(() => _uploading.Remove(captureId),
                CancellationToken.None);
        }
    }

    public async Task EndAsync(
        Owner owner, CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            var value = await OwnedAsync(owner, paired: false, cancellationToken);
            await store.DeleteAsync(value, cancellationToken);
            var waiter = RemovePendingWaiter(value.Session);
            waiter?.Timeout.Cancel();
            waiter?.Completion.TrySetException(ApiException.Missing());
            foreach (var key in _postedFrames
                         .Where(item => item.Value.SessionId == value.Session.Id)
                         .Select(item => item.Key).ToArray())
            {
                _postedFrames.Remove(key);
            }
        }, cancellationToken);

    public async Task RecoverAsync(CancellationToken cancellationToken = default) =>
        await LockedAsync(async () =>
        {
            await foreach (var value in store.AllAsync(cancellationToken))
            {
                var session = value.Session;
                session.Generation++;
                session.Sharing = false;
                session.GraphPostRequest = null;
                session.GraphPostError = null;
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
            }
        }, cancellationToken);

    private async Task<Frame> CaptureForAsync(
        string id, string? commandId, CancellationToken cancellationToken)
    {
        var completion = await LockedAsync(async () =>
        {
            var value = await LoadAsync(id, cancellationToken);
            var session = value.Session;
            if (commandId is not null)
            {
                var command = FindCommand(session, commandId);
                ValidateRunning(session, command);
                if (!command.Analyze)
                {
                    throw ApiException.Conflict(
                        "An explicitly requested analysis is required.");
                }
            }
            if (!session.Paired || !session.Sharing)
            {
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
            var source = new TaskCompletionSource<Frame>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var timeout = new CancellationTokenSource();
            _waiters[captureId] = new CaptureWaiter(
                id, commandId, session.Generation, source, timeout);
            _ = ExpireCaptureAsync(captureId, timeout.Token);
            return source.Task;
        }, cancellationToken);

        return await completion.WaitAsync(cancellationToken);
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
                waiter.Completion.TrySetException(new ApiException(
                    408, "capture_timeout",
                    "No frame arrived. Keep the companion open and try again."));
                var current = await store.GetAsync(waiter.SessionId);
                if (current?.Session.PendingCapture?.Id == captureId)
                {
                    current.Session.PendingCapture = null;
                    await store.SaveAsync(current);
                }
            }, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<StoredSession> RedeemPairAsync(
        string code, Owner? expectedOwner, CancellationToken cancellationToken)
    {
        var id = code.Split('.', 2)[0];
        if (!Guid.TryParse(id, out _))
        {
            throw ApiException.Missing();
        }
        var value = await LoadAsync(id, cancellationToken);
        var session = value.Session;
        var candidate = SHA256.HashData(Encoding.UTF8.GetBytes(code));
        var stored = session.PairingHash is null
            ? new byte[32]
            : Convert.FromHexString(session.PairingHash);
        var matches = stored.Length == candidate.Length &&
                      CryptographicOperations.FixedTimeEquals(stored, candidate);
        if (!matches || session.PairingHash is null ||
            session.PairingExpires.GetValueOrDefault() <
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() ||
            expectedOwner is not null &&
            (expectedOwner.TenantId != session.TenantId ||
             expectedOwner.UserId != session.UserId ||
             expectedOwner.SessionId is not null &&
             expectedOwner.SessionId != session.Id))
        {
            throw ApiException.Missing();
        }

        session.Paired = true;
        session.PairingHash = null;
        session.PairingExpires = null;
        session.GraphPostError = null;
        await store.SaveAsync(value, cancellationToken);
        return value;
    }

    private async Task<bool> ExpireGraphPostAsync(
        StoredSession value, CancellationToken cancellationToken)
    {
        var request = value.Session.GraphPostRequest;
        if (request?.Status == "pending" &&
            request.ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
        {
            value.Session.GraphPostRequest = null;
            value.Session.GraphPostError =
                "Screenshot request expired. Open the Teams Live session tab, sign in, and request the screenshot again.";
            await store.SaveAsync(value, cancellationToken);
            return true;
        }
        return false;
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
        SessionStore.AssertSize(session, 12 * 1024);
        return command;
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

    private async Task<StoredSession> OwnedAsync(
        Owner owner,
        bool paired = true,
        CancellationToken cancellationToken = default)
    {
        var value = await store.ByOwnerAsync(owner, cancellationToken);
        if (value is null ||
            owner.SessionId is not null && value.Session.Id != owner.SessionId ||
            paired && !value.Session.Paired)
        {
            throw ApiException.Missing();
        }
        return value;
    }

    private static void AddEvent(
        SupportSession session, string role, string text, string source) =>
        session.Events.Add(new SessionEvent(
            Guid.NewGuid().ToString(), role, text, source, DateTimeOffset.UtcNow));

    private void RemoveExpiredPostedFrames()
    {
        foreach (var id in _postedFrames
                     .Where(item => item.Value.Expires <= DateTimeOffset.UtcNow)
                     .Select(item => item.Key).ToArray())
        {
            _postedFrames.Remove(id);
        }
    }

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

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}
