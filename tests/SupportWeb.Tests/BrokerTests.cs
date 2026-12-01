using System.Text.Json;
using SkiaSharp;
using TeamsSupport.Web;

namespace SupportWeb.Tests;

public sealed class BrokerTests
{
    private readonly string _tenantId = Guid.NewGuid().ToString();
    private readonly string _userId = Guid.NewGuid().ToString();

    [Fact]
    public async Task CompanionFindsItsSessionByOwnerWithoutPairing()
    {
        var broker = new Broker(new MemorySessionStore(), _tenantId, new MemoryScreenshotStore());
        var binding = await BindAsync(broker);

        var session = await broker.SessionAsync(new Owner(_tenantId, _userId));

        Assert.Equal(binding.SessionId, session.Id);
        var other = await Assert.ThrowsAsync<ApiException>(() =>
            broker.SessionAsync(new Owner(_tenantId, Guid.NewGuid().ToString())));
        Assert.Equal(404, other.StatusCode);
        var otherTenant = await Assert.ThrowsAsync<ApiException>(() =>
            broker.SessionAsync(new Owner(Guid.NewGuid().ToString(), _userId)));
        Assert.Equal(404, otherTenant.StatusCode);
    }

    [Fact]
    public async Task CompanionSessionNeverIncludesTheTranscript()
    {
        var broker = new Broker(new MemorySessionStore(), _tenantId, new MemoryScreenshotStore());
        await BindAsync(broker, text: "my secret question");

        var json = JsonSerializer.Serialize(
            await broker.SessionAsync(new Owner(_tenantId, _userId)), JsonDefaults.Options);

        Assert.DoesNotContain("events", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("my secret question", json);
    }

    [Fact]
    public async Task LongPollReturnsAPendingCaptureImmediately()
    {
        var (broker, owner, capture) = await PendingCaptureAsync();

        var session = await broker.WaitForCaptureRequestAsync(
            owner, new CompanionState(capture.Generation, true), TimeSpan.FromMinutes(1));

        Assert.Equal(capture.Id, session?.PendingCapture?.Id);
    }

    [Fact]
    public async Task LongPollWakesWhenACaptureIsRequested()
    {
        var broker = new Broker(
            new MemorySessionStore(), _tenantId, new MemoryScreenshotStore(), TimeSpan.FromSeconds(5));
        var owner = new Owner(_tenantId, _userId);
        var analysis = await SharingAnalysisAsync(broker, owner);
        var current = await broker.SessionAsync(owner);
        var poll = broker.WaitForCaptureRequestAsync(
            owner, new CompanionState(current.Generation, current.Sharing), TimeSpan.FromMinutes(1));
        await Task.Delay(50);
        Assert.False(poll.IsCompleted);

        _ = broker.CaptureAsync(analysis.SessionId, analysis.CommandId);

        var session = await poll.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(session?.PendingCapture);
    }

    [Fact]
    public async Task LongPollReturnsAtOnceWhenTheCompanionIsOutOfDateAndNullOnTimeout()
    {
        var broker = new Broker(new MemorySessionStore(), _tenantId, new MemoryScreenshotStore());
        var owner = new Owner(_tenantId, _userId);
        await BindAsync(broker);
        var current = await broker.SessionAsync(owner);

        Assert.NotNull(await broker.WaitForCaptureRequestAsync(
            owner, new CompanionState(null, null), TimeSpan.FromMinutes(1)));
        Assert.NotNull(await broker.WaitForCaptureRequestAsync(
            owner, new CompanionState(current.Generation, !current.Sharing), TimeSpan.FromMinutes(1)));
        Assert.Null(await broker.WaitForCaptureRequestAsync(
            owner, new CompanionState(current.Generation, current.Sharing), TimeSpan.FromMilliseconds(50)));
    }

    [Fact]
    public async Task LongPollWakesWhenSharingStops()
    {
        var broker = new Broker(new MemorySessionStore(), _tenantId, new MemoryScreenshotStore());
        var owner = new Owner(_tenantId, _userId);
        await BindAsync(broker);
        var shared = await broker.SharingAsync(owner, true);
        var poll = broker.WaitForCaptureRequestAsync(
            owner, new CompanionState(shared.Generation, true), TimeSpan.FromMinutes(1));

        await broker.SharingAsync(owner, false);

        var session = await poll.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(session?.Sharing);
    }

    [Fact]
    public async Task DuplicateTeamsActivityCreatesOneCommand()
    {
        var broker = new Broker(new MemorySessionStore(), _tenantId, new MemoryScreenshotStore());
        var activityId = Guid.NewGuid().ToString();
        var first = await BindAsync(broker, activityId);
        var second = await BindAsync(broker, activityId);

        Assert.Equal(Property(first, "commandId"), Property(second, "commandId"));
        Assert.True(JsonSerializer.SerializeToElement(
            second, JsonDefaults.Options).GetProperty("duplicate").GetBoolean());
    }

    [Fact]
    public async Task TextCommandsCannotRequestBackChannelCaptures()
    {
        var broker = new Broker(new MemorySessionStore(), _tenantId, new MemoryScreenshotStore());
        var owner = new Owner(_tenantId, _userId);
        var binding = await BindAsync(broker);
        await broker.SharingAsync(owner, true);
        await broker.ClaimAsync(Property(binding, "sessionId"), Property(binding, "commandId"));

        var error = await Assert.ThrowsAsync<ApiException>(() =>
            broker.CaptureAsync(Property(binding, "sessionId"), Property(binding, "commandId")));

        Assert.Equal(409, error.StatusCode);
        Assert.Contains("explicitly requested analysis", error.Message);
        var session = JsonSerializer.SerializeToElement(
            await broker.SessionAsync(owner), JsonDefaults.Options);
        Assert.False(session.TryGetProperty("pendingCapture", out _));
    }

    [Fact]
    public async Task CaptureWaitsForValidatedFrameAndReturnsExactBytes()
    {
        var screenshots = new MemoryScreenshotStore();
        var broker = new Broker(
            new MemorySessionStore(), _tenantId, screenshots, TimeSpan.FromSeconds(2));
        var owner = new Owner(_tenantId, _userId);
        var initial = await BindAsync(broker);
        await broker.ClaimAsync(
            Property(initial, "sessionId"), Property(initial, "commandId"));
        await broker.CompleteAsync(
            Property(initial, "sessionId"), Property(initial, "commandId"),
            "Open the companion.");
        await broker.SharingAsync(owner, true);

        var analysis = await BindAsync(
            broker, Guid.NewGuid().ToString(), "/analyze", true);
        await broker.ClaimAsync(
            Property(analysis, "sessionId"), Property(analysis, "commandId"));
        var captureTask = broker.CaptureAsync(
            Property(analysis, "sessionId"), Property(analysis, "commandId"));

        JsonElement session = default;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            session = JsonSerializer.SerializeToElement(
                await broker.SessionAsync(owner), JsonDefaults.Options);
            if (session.TryGetProperty("pendingCapture", out var value) &&
                value.ValueKind == JsonValueKind.Object)
            {
                break;
            }
            await Task.Delay(10);
        }
        var pending = session.GetProperty("pendingCapture");
        var image = Png();
        var id = pending.GetProperty("id").GetString()!;
        var generation = pending.GetProperty("generation").GetInt32();
        Assert.True(pending.GetProperty("pageTextAllowed").GetBoolean());
        await Assert.ThrowsAsync<ApiException>(() =>
            broker.UploadAsync(owner with { UserId = Guid.NewGuid().ToString() },
                id, generation, image, "image/png", pageText: "A heading"));
        await Assert.ThrowsAsync<ApiException>(() =>
            broker.UploadAsync(owner, id, generation + 1, image, "image/png", pageText: "A heading"));
        await Assert.ThrowsAsync<ApiException>(() =>
            broker.UploadAsync(owner, id, generation, image, "image/png", pageText: "A heading", overview: [1, 2, 3]));
        await broker.UploadAsync(
            owner, id, generation, image, "image/png", pageText: "A visible page heading", overview: image);

        var frame = await captureTask;
        Assert.Equal("image/png", frame.Type);
        Assert.Equal(image, frame.Bytes);
        Assert.Equal("A visible page heading", frame.PageText);
        Assert.Equal(image, frame.Overview);
        Assert.Equal(pending.GetProperty("id").GetString(), frame.CaptureId);
        Assert.Single(screenshots.Frames);
        await broker.AcknowledgeCaptureAsync(
            Property(analysis, "sessionId"), Property(analysis, "commandId"), frame.CaptureId);
        await broker.AcknowledgeCaptureAsync(
            Property(analysis, "sessionId"), Property(analysis, "commandId"), frame.CaptureId);
        Assert.Empty(screenshots.Frames);
    }

    [Fact]
    public async Task SpecialistResponseIdIsPersistedForTheNextClaimOnAnyInstance()
    {
        var store = new MemorySessionStore();
        var first = new Broker(store, _tenantId, new MemoryScreenshotStore());
        var bound = await BindAsync(first, Guid.NewGuid().ToString(), "help one", false);
        var sessionId = Property(bound, "sessionId");
        var claimed = JsonSerializer.SerializeToElement(
            await first.ClaimAsync(sessionId, Property(bound, "commandId")), JsonDefaults.Options);
        Assert.False(claimed.TryGetProperty("specialistResponseId", out _));
        await first.CompleteAsync(sessionId, Property(bound, "commandId"), "answer", "caresp_1");

        var second = new Broker(store, _tenantId, new MemoryScreenshotStore());
        var next = await BindAsync(second, Guid.NewGuid().ToString(), "help two", false);
        var nextClaim = JsonSerializer.SerializeToElement(
            await second.ClaimAsync(sessionId, Property(next, "commandId")), JsonDefaults.Options);
        Assert.Equal("caresp_1", nextClaim.GetProperty("specialistResponseId").GetString());

        await second.CompleteAsync(sessionId, Property(next, "commandId"), "no specialist this turn");
        var third = await BindAsync(second, Guid.NewGuid().ToString(), "help three", false);
        var thirdClaim = JsonSerializer.SerializeToElement(
            await second.ClaimAsync(sessionId, Property(third, "commandId")), JsonDefaults.Options);
        Assert.Equal("caresp_1", thirdClaim.GetProperty("specialistResponseId").GetString());
    }

    [Fact]
    public async Task LongRunningSessionTrimsOldHistoryInsteadOfFailingWithSessionFull()
    {
        var broker = new Broker(new MemorySessionStore(), _tenantId, new MemoryScreenshotStore());
        var longReply = new string('x', 1500);

        for (var i = 0; i < 30; i++)
        {
            var bound = await BindAsync(broker, Guid.NewGuid().ToString(), $"help turn {i}", false);
            var sessionId = Property(bound, "sessionId");
            var commandId = Property(bound, "commandId");
            await broker.ClaimAsync(sessionId, commandId);
            await broker.CompleteAsync(sessionId, commandId, $"{longReply} #{i}");
        }

        var latest = await BindAsync(broker, Guid.NewGuid().ToString(), "help final", false);
        var claimed = await broker.ClaimAsync(Property(latest, "sessionId"), Property(latest, "commandId"));
        var history = JsonSerializer.SerializeToElement(claimed, JsonDefaults.Options)
            .GetProperty("history");
        Assert.True(history.GetArrayLength() > 0);
        Assert.Contains(
            history.EnumerateArray(),
            e => e.GetProperty("text").GetString() == "help final");
    }

    [Fact]
    public async Task PageTextIsBoundedBeforeCaptureCompletes()
    {
        var broker = new Broker(new MemorySessionStore(), _tenantId, new MemoryScreenshotStore());
        await Assert.ThrowsAsync<ApiException>(() =>
            broker.UploadAsync(new Owner(_tenantId, _userId),
                Guid.NewGuid().ToString(), 1, Png(), "image/png",
                pageText: new string('x', 20001)));
    }

    private async Task<(Broker Broker, Owner Owner, CompanionCaptureRequest Capture)> PendingCaptureAsync()
    {
        var broker = new Broker(
            new MemorySessionStore(), _tenantId, new MemoryScreenshotStore(), TimeSpan.FromSeconds(5));
        var owner = new Owner(_tenantId, _userId);
        var analysis = await SharingAnalysisAsync(broker, owner);
        _ = broker.CaptureAsync(analysis.SessionId, analysis.CommandId);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if ((await broker.SessionAsync(owner)).PendingCapture is { } pending)
            {
                return (broker, owner, pending);
            }
            await Task.Delay(10);
        }
        throw new TimeoutException("No capture became pending.");
    }

    private async Task<ConversationBinding> SharingAnalysisAsync(Broker broker, Owner owner)
    {
        var initial = await BindAsync(broker);
        await broker.ClaimAsync(initial.SessionId, initial.CommandId);
        await broker.CompleteAsync(initial.SessionId, initial.CommandId, "Open the companion.");
        await broker.SharingAsync(owner, true);
        var analysis = await BindAsync(broker, Guid.NewGuid().ToString(), "/analyze", true);
        await broker.ClaimAsync(analysis.SessionId, analysis.CommandId);
        return analysis;
    }

    private Task<ConversationBinding> BindAsync(
        Broker broker,
        string? activityId = null,
        string text = "/share",
        bool analyze = false) =>
        broker.BindConversationAsync(
            _tenantId,
            _userId,
            JsonSerializer.SerializeToElement(new
            {
                channelId = "msteams",
                conversation = new
                {
                    id = "trusted",
                    conversationType = "personal",
                },
            }),
            activityId ?? Guid.NewGuid().ToString(),
            text,
            analyze,
            null);

    private static string Property(object value, string name) =>
        JsonSerializer.SerializeToElement(value, JsonDefaults.Options)
            .GetProperty(name).GetString()!;

    private static byte[] Png()
    {
        using var bitmap = new SKBitmap(4, 4);
        bitmap.Erase(SKColors.White);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
