using System.Text.Json;
using SkiaSharp;
using TeamsSupport.Web;

namespace SupportWeb.Tests;

public sealed class BrokerTests
{
    private readonly string _tenantId = Guid.NewGuid().ToString();
    private readonly string _userId = Guid.NewGuid().ToString();

    [Theory]
    [InlineData("api://support.example/api-client", "hosted-bot", true)]
    [InlineData("api://support.example/botid-hosted-bot", "hosted-bot", true)]
    [InlineData("api://support.example/botid-another-bot", "hosted-bot", false)]
    [InlineData("api://support.example/botid-hosted-bot", null, false)]
    [InlineData("api://support.example/another-api", "hosted-bot", false)]
    [InlineData("https://support.example/botid-hosted-bot", "hosted-bot", false)]
    public void ResourceUriRemainsBoundToTheConfiguredApiOrBot(
        string resourceUri, string? botId, bool expected) =>
        Assert.Equal(expected, AuthConfiguration.SupportsResourceUri(
            resourceUri, "api-client", botId));

    [Fact]
    public async Task PairingIsOwnerBoundSingleUseAndNotStoredInPlainText()
    {
        var store = new MemorySessionStore();
        var broker = new Broker(store, _tenantId, new MemoryScreenshotStore());
        var binding = await BindAsync(broker);
        var owner = new Owner(_tenantId, _userId);

        var stored = await store.GetAsync(Property(binding, "sessionId"));
        Assert.DoesNotContain(
            Property(binding, "pairingCode"),
            JsonSerializer.Serialize(stored, JsonDefaults.Options));
        await Assert.ThrowsAsync<ApiException>(() =>
            broker.PairAsync(
                owner with { UserId = Guid.NewGuid().ToString() },
                Property(binding, "pairingCode")));

        var paired = JsonSerializer.SerializeToElement(
            await broker.PairAsync(owner, Property(binding, "pairingCode")),
            JsonDefaults.Options);
        Assert.Equal(Property(binding, "sessionId"),
            paired.GetProperty("id").GetString());
        await Assert.ThrowsAsync<ApiException>(() =>
            broker.PairAsync(owner, Property(binding, "pairingCode")));
    }

    [Fact]
    public async Task LocalRedeemCanIgnoreSyntheticPlaygroundOwner()
    {
        var store = new MemorySessionStore();
        var broker = new Broker(store, _tenantId, new MemoryScreenshotStore());
        var binding = await BindAsync(broker);

        var redeemed = await broker.RedeemAsync(
            Property(binding, "pairingCode"), null);

        Assert.Equal(_userId, redeemed.Owner.UserId);
        Assert.Equal(Property(binding, "sessionId"), redeemed.Owner.SessionId);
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
        await broker.PairAsync(owner, Property(binding, "pairingCode"));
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
        await broker.PairAsync(owner, Property(initial, "pairingCode"));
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

    private Task<object> BindAsync(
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
