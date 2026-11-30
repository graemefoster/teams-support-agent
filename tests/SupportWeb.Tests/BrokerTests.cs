using System.Text.Json;
using SkiaSharp;
using TeamsSupport.Web;

namespace SupportWeb.Tests;

public sealed class BrokerTests
{
    private readonly string _tenantId = Guid.NewGuid().ToString();
    private readonly string _userId = Guid.NewGuid().ToString();

    [Fact]
    public async Task PairingIsOwnerBoundSingleUseAndNotStoredInPlainText()
    {
        var store = new MemorySessionStore();
        var broker = new Broker(store, _tenantId);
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
        var broker = new Broker(store, _tenantId);
        var binding = await BindAsync(broker);

        var redeemed = await broker.RedeemAsync(
            Property(binding, "pairingCode"), null);

        Assert.Equal(_userId, redeemed.Owner.UserId);
        Assert.Equal(Property(binding, "sessionId"), redeemed.Owner.SessionId);
    }

    [Fact]
    public async Task DuplicateTeamsActivityCreatesOneCommand()
    {
        var broker = new Broker(new MemorySessionStore(), _tenantId);
        var activityId = Guid.NewGuid().ToString();
        var first = await BindAsync(broker, activityId);
        var second = await BindAsync(broker, activityId);

        Assert.Equal(Property(first, "commandId"), Property(second, "commandId"));
        Assert.True(JsonSerializer.SerializeToElement(
            second, JsonDefaults.Options).GetProperty("duplicate").GetBoolean());
    }

    [Fact]
    public async Task CaptureWaitsForValidatedFrameAndReturnsExactBytes()
    {
        var broker = new Broker(
            new MemorySessionStore(), _tenantId, TimeSpan.FromSeconds(2));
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
    }

    [Fact]
    public async Task PageTextCannotBeSentForScreenshotOnlyRequest()
    {
        var broker = new Broker(
            new MemorySessionStore(), _tenantId, TimeSpan.FromSeconds(2));
        var owner = new Owner(_tenantId, _userId);
        var initial = await BindAsync(broker);
        await broker.PairAsync(owner, Property(initial, "pairingCode"));
        await broker.ClaimAsync(
            Property(initial, "sessionId"), Property(initial, "commandId"));
        await broker.CompleteAsync(
            Property(initial, "sessionId"), Property(initial, "commandId"),
            "Open the companion.");
        await broker.SharingAsync(owner, true);
        var capture = broker.SnapshotAsync(owner);
        JsonElement session = default;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            session = JsonSerializer.SerializeToElement(
                await broker.SessionAsync(owner), JsonDefaults.Options);
            if (session.TryGetProperty("pendingCapture", out var value) &&
                value.ValueKind == JsonValueKind.Object) break;
            await Task.Delay(10);
        }
        var pending = session.GetProperty("pendingCapture");
        Assert.False(pending.GetProperty("pageTextAllowed").GetBoolean());
        var id = pending.GetProperty("id").GetString()!;
        var generation = pending.GetProperty("generation").GetInt32();

        await Assert.ThrowsAsync<ApiException>(() =>
            broker.UploadAsync(owner, id, generation, Png(), "image/png", pageText: "private"));
        var image = Png();
        await broker.UploadAsync(owner, id, generation, image, "image/png");
        Assert.Null((await capture).PageText);
    }

    [Fact]
    public async Task PageTextIsBoundedBeforeCaptureCompletes()
    {
        var broker = new Broker(new MemorySessionStore(), _tenantId);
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
