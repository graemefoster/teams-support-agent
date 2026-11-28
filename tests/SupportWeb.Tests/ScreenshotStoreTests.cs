using System.Text.Json;
using System.Net;
using Azure;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Options;
using SkiaSharp;
using TeamsSupport.Web;

namespace SupportWeb.Tests;

public sealed class ScreenshotStoreTests : IAsyncLifetime
{
    private readonly BlobContainerClient _container = new BlobServiceClient(
        Environment.GetEnvironmentVariable("SUPPORT_TEST_BLOB_CONNECTION_STRING") ??
        "UseDevelopmentStorage=true")
        .GetBlobContainerClient($"capture-test-{Guid.NewGuid():N}");
    private readonly TestClock _clock = new();
    private readonly Owner _owner = new(
        Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString());

    public async Task InitializeAsync() => await _container.CreateAsync(PublicAccessType.None);
    public async Task DisposeAsync() => await _container.DeleteIfExistsAsync();

    [AzuriteFact]
    public async Task ImagesSurviveStoreRestartRemainPrivateAndCannotBeOverwritten()
    {
        var address = Address();
        var frame = Png();
        await Store().SaveAsync(address, frame, CancellationToken.None);

        var read = await Store().ReadAsync(address, CancellationToken.None);
        Assert.Equal(frame.Bytes, read.Bytes);
        Assert.Equal(frame.Type, read.Type);
        var error = await Assert.ThrowsAsync<RequestFailedException>(() =>
            Store().SaveAsync(address, frame, CancellationToken.None));
        Assert.Equal(409, error.Status);
        var access = await _container.GetAccessPolicyAsync();
        Assert.Equal(PublicAccessType.None, access.Value.BlobPublicAccess);
        Assert.DoesNotContain(_owner.TenantId, address.BlobName);
        Assert.DoesNotContain(_owner.UserId, address.BlobName);
    }

    [AzuriteFact]
    public async Task ExpiryRejectsReadsAndSweepDeletesOnlyExpiredImages()
    {
        var expired = Address();
        await Store().SaveAsync(expired, Png(), CancellationToken.None);
        _clock.Advance(TimeSpan.FromMinutes(4));
        var fresh = Address();
        await Store().SaveAsync(fresh, Png(), CancellationToken.None);
        _clock.Advance(TimeSpan.FromMinutes(1));

        var error = await Assert.ThrowsAsync<ApiException>(() =>
            Store().ReadAsync(expired, CancellationToken.None));
        Assert.Equal(410, error.StatusCode);
        await Store().SweepAsync(CancellationToken.None);

        Assert.False(await _container.GetBlobClient(expired.BlobName).ExistsAsync());
        Assert.True(await _container.GetBlobClient(fresh.BlobName).ExistsAsync());
    }

    [AzuriteFact]
    public async Task FailedDeletionLeavesAnExpiringBlobThatANewSweeperCanRemove()
    {
        var address = Address();
        await Store().SaveAsync(address, Png(), CancellationToken.None);
        using var http = new HttpClient(new DeleteFailureHandler());
        var options = new BlobClientOptions { Transport = new HttpClientTransport(http) };
        options.Retry.MaxRetries = 0;
        var failingContainer = new BlobServiceClient(
            Environment.GetEnvironmentVariable("SUPPORT_TEST_BLOB_CONNECTION_STRING"), options)
            .GetBlobContainerClient(_container.Name);
        var failingStore = new BlobScreenshotStore(failingContainer,
            Options.Create(new ScreenshotOptions { Retention = TimeSpan.FromMinutes(5) }), _clock);

        await Assert.ThrowsAsync<RequestFailedException>(() =>
            failingStore.DeleteAsync(address, CancellationToken.None));
        Assert.True(await _container.GetBlobClient(address.BlobName).ExistsAsync());
        _clock.Advance(TimeSpan.FromMinutes(5));
        await Store().SweepAsync(CancellationToken.None);
        Assert.False(await _container.GetBlobClient(address.BlobName).ExistsAsync());
    }

    [AzuriteFact]
    public async Task ScopeCannotReadOrDeleteAnotherOwnerOrGeneration()
    {
        var address = Address();
        await Store().SaveAsync(address, Png(), CancellationToken.None);
        var intruder = address with { Owner = _owner with { UserId = Guid.NewGuid().ToString() } };
        await Assert.ThrowsAsync<ApiException>(() =>
            Store().ReadAsync(intruder, CancellationToken.None));
        await Store().DeleteAsync(intruder, CancellationToken.None);
        await Store().DeleteAsync(address with { Generation = 2 }, CancellationToken.None);

        Assert.True(await _container.GetBlobClient(address.BlobName).ExistsAsync());
        await Store().DeleteSessionAsync(intruder.Owner, CancellationToken.None);
        Assert.True(await _container.GetBlobClient(address.BlobName).ExistsAsync());
        await Store().DeleteSessionAsync(_owner, CancellationToken.None);
        Assert.False(await _container.GetBlobClient(address.BlobName).ExistsAsync());
    }

    [AzuriteTheory]
    [InlineData("ack")]
    [InlineData("stop")]
    [InlineData("end")]
    [InlineData("complete")]
    [InlineData("fail")]
    public async Task BrokerDeletesPersistedImagesAfterConsumptionOrCancellation(string operation)
    {
        var screenshots = Store();
        var broker = new Broker(new MemorySessionStore(), _owner.TenantId, screenshots);
        var first = await BindAsync(broker, false);
        var sessionId = first.GetProperty("sessionId").GetString()!;
        var owner = _owner with { SessionId = sessionId };
        await broker.PairAsync(owner,
            first.GetProperty("pairingCode").GetString()!);
        var initialCommandId = first.GetProperty("commandId").GetString()!;
        await broker.ClaimAsync(sessionId, initialCommandId);
        await broker.CompleteAsync(sessionId, initialCommandId, "Ready to share.");
        await broker.SharingAsync(owner, true);
        var binding = await BindAsync(broker, true);
        var commandId = binding.GetProperty("commandId").GetString()!;
        await broker.ClaimAsync(sessionId, commandId);
        var capture = broker.CaptureAsync(sessionId, commandId);
        var session = JsonSerializer.SerializeToElement(
            await broker.SessionAsync(owner), JsonDefaults.Options);
        var pending = session.GetProperty("pendingCapture");
        var frame = Png();
        await broker.UploadAsync(owner, pending.GetProperty("id").GetString()!,
            pending.GetProperty("generation").GetInt32(), frame.Bytes, frame.Type);
        var received = await capture;
        var address = new ScreenshotAddress(
            _owner with { SessionId = sessionId }, commandId,
            pending.GetProperty("generation").GetInt32(), received.CaptureId);
        Assert.Equal(frame.Bytes, received.Bytes);
        Assert.True(await _container.GetBlobClient(address.BlobName).ExistsAsync());

        switch (operation)
        {
            case "ack":
                await broker.AcknowledgeCaptureAsync(sessionId, commandId, received.CaptureId);
                await broker.AcknowledgeCaptureAsync(sessionId, commandId, received.CaptureId);
                break;
            case "stop":
                await broker.SharingAsync(owner, false);
                break;
            case "end":
                await broker.EndAsync(owner);
                break;
            case "complete":
                await broker.CompleteAsync(sessionId, commandId, "Analysis complete.");
                break;
            case "fail":
                await broker.FailAsync(sessionId, commandId, "Analysis failed.");
                break;
        }

        Assert.False(await _container.GetBlobClient(address.BlobName).ExistsAsync());
    }

    private async Task<JsonElement> BindAsync(Broker broker, bool analyze) =>
        JsonSerializer.SerializeToElement(await broker.BindConversationAsync(
            _owner.TenantId, _owner.UserId,
            JsonSerializer.SerializeToElement(new { conversation = new { id = "test" } }),
            Guid.NewGuid().ToString(), analyze ? "/analyze" : "/share", analyze, null),
            JsonDefaults.Options);

    private BlobScreenshotStore Store() => new(_container,
        Options.Create(new ScreenshotOptions { Retention = TimeSpan.FromMinutes(5) }), _clock);

    private ScreenshotAddress Address() => new(_owner, Guid.NewGuid().ToString(),
        1, Guid.NewGuid().ToString());

    private static Frame Png()
    {
        using var bitmap = new SKBitmap(4, 4);
        bitmap.Erase(SKColors.White);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return new Frame(data.ToArray(), "image/png");
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan interval) => _now += interval;
    }

    private sealed class DeleteFailureHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}

public sealed class AzuriteFactAttribute : FactAttribute
{
    public AzuriteFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SUPPORT_TEST_BLOB_CONNECTION_STRING")))
        {
            Skip = "Set SUPPORT_TEST_BLOB_CONNECTION_STRING to run isolated Azurite integration tests.";
        }
    }
}

public sealed class AzuriteTheoryAttribute : TheoryAttribute
{
    public AzuriteTheoryAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SUPPORT_TEST_BLOB_CONNECTION_STRING")))
        {
            Skip = "Set SUPPORT_TEST_BLOB_CONNECTION_STRING to run isolated Azurite integration tests.";
        }
    }
}
