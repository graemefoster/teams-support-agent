using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Options;

namespace TeamsSupport.Web;

public sealed class ScreenshotOptions
{
    [Required]
    public string ContainerName { get; set; } = "";

    public string ServiceUri { get; set; } = "";

    public TimeSpan Retention { get; set; }
    public TimeSpan SweepInterval { get; set; }
}

public sealed record ScreenshotAddress(
    Owner Owner, string CommandId, int Generation, string CaptureId)
{
    public string SessionPrefix =>
        $"{SessionStore.OwnerKey(Owner)}/{Guid.Parse(Owner.SessionId!):D}/";

    public string BlobName =>
        $"{SessionPrefix}{Guid.Parse(CommandId):D}/{Generation.ToString(CultureInfo.InvariantCulture)}/{Guid.Parse(CaptureId):D}";
}

public interface IScreenshotStore
{
    Task SaveAsync(ScreenshotAddress address, Frame frame, CancellationToken cancellationToken);
    Task<Frame> ReadAsync(ScreenshotAddress address, CancellationToken cancellationToken);
    Task DeleteAsync(ScreenshotAddress address, CancellationToken cancellationToken);
    Task DeleteSessionAsync(Owner owner, CancellationToken cancellationToken);
    Task SweepAsync(CancellationToken cancellationToken);
}

public sealed class BlobScreenshotStore(
    BlobContainerClient container,
    IOptions<ScreenshotOptions> options,
    TimeProvider clock) : IScreenshotStore
{
    private const string ExpiresMetadata = "expires";

    public async Task SaveAsync(
        ScreenshotAddress address, Frame frame, CancellationToken cancellationToken)
    {
        await container.GetBlobClient(address.BlobName).UploadAsync(
            BinaryData.FromBytes(frame.Bytes),
            new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
                HttpHeaders = new BlobHttpHeaders { ContentType = frame.Type },
                Metadata = new Dictionary<string, string>
                {
                    [ExpiresMetadata] = clock.GetUtcNow().Add(options.Value.Retention)
                        .ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                },
            },
            cancellationToken);
    }

    public async Task<Frame> ReadAsync(
        ScreenshotAddress address, CancellationToken cancellationToken)
    {
        try
        {
            var blob = container.GetBlobClient(address.BlobName);
            var properties = await blob.GetPropertiesAsync(cancellationToken: cancellationToken);
            if (Expired(properties.Value.Metadata))
            {
                throw new ApiException(410, "capture_expired", "The captured image has expired.");
            }
            var response = await blob.DownloadContentAsync(
                new BlobDownloadOptions
                {
                    Conditions = new BlobRequestConditions { IfMatch = properties.Value.ETag },
                }, cancellationToken);
            if (Expired(response.Value.Details.Metadata))
            {
                throw new ApiException(410, "capture_expired", "The captured image has expired.");
            }
            return new Frame(response.Value.Content.ToArray(), response.Value.Details.ContentType);
        }
        catch (RequestFailedException error) when (error.Status == 404)
        {
            throw ApiException.Missing();
        }
    }

    public async Task DeleteAsync(
        ScreenshotAddress address, CancellationToken cancellationToken) =>
        await container.GetBlobClient(address.BlobName).DeleteIfExistsAsync(
            cancellationToken: cancellationToken);

    public async Task DeleteSessionAsync(Owner owner, CancellationToken cancellationToken)
    {
        var prefix = $"{SessionStore.OwnerKey(owner)}/{Guid.Parse(owner.SessionId!):D}/";
        await foreach (var blob in container.GetBlobsAsync(
            BlobTraits.None, BlobStates.None, prefix, cancellationToken))
        {
            await container.GetBlobClient(blob.Name).DeleteIfExistsAsync(
                conditions: new BlobRequestConditions { IfMatch = blob.Properties.ETag },
                cancellationToken: cancellationToken);
        }
    }

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        await foreach (var blob in container.GetBlobsAsync(
            BlobTraits.Metadata, BlobStates.None, null, cancellationToken))
        {
            if (Expired(blob.Metadata))
            {
                await container.GetBlobClient(blob.Name).DeleteIfExistsAsync(
                    conditions: new BlobRequestConditions { IfMatch = blob.Properties.ETag },
                    cancellationToken: cancellationToken);
            }
        }
    }

    private bool Expired(IDictionary<string, string> metadata) =>
        !metadata.TryGetValue(ExpiresMetadata, out var value) ||
        !long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var expires) ||
        expires <= clock.GetUtcNow().ToUnixTimeMilliseconds();
}

public sealed class ScreenshotCleanupService(
    IScreenshotStore screenshots,
    IOptions<ScreenshotOptions> options,
    ILogger<ScreenshotCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.SweepInterval);
        do
        {
            try
            {
                await screenshots.SweepAsync(stoppingToken);
            }
            catch (RequestFailedException error)
            {
                logger.LogError("screenshot_cleanup_failed status={Status} code={Code}",
                    error.Status, error.ErrorCode);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
