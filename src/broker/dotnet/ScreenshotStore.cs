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

    public string OverviewBlobName => $"{BlobName}.overview";

    public string PageTextBlobName => $"{BlobName}.md";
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
        await UploadAsync(address.BlobName, BinaryData.FromBytes(frame.Bytes), frame.Type, cancellationToken);
        if (frame.Overview is not null)
        {
            await UploadAsync(address.OverviewBlobName, BinaryData.FromBytes(frame.Overview),
                frame.Type, cancellationToken);
        }
        if (frame.PageText is not null)
        {
            await UploadAsync(address.PageTextBlobName, BinaryData.FromString(frame.PageText),
                "text/markdown; charset=utf-8", cancellationToken);
        }
    }

    private async Task UploadAsync(
        string name, BinaryData content, string contentType, CancellationToken cancellationToken) =>
        await container.GetBlobClient(name).UploadAsync(
            content,
            new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
                HttpHeaders = new BlobHttpHeaders { ContentType = contentType },
                Metadata = new Dictionary<string, string>
                {
                    [ExpiresMetadata] = clock.GetUtcNow().Add(options.Value.Retention)
                        .ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                },
            },
            cancellationToken);

    public async Task<Frame> ReadAsync(
        ScreenshotAddress address, CancellationToken cancellationToken)
    {
        var viewport = await DownloadAsync(address.BlobName, cancellationToken)
            ?? throw ApiException.Missing();
        var overview = await DownloadAsync(address.OverviewBlobName, cancellationToken);
        var pageText = await DownloadAsync(address.PageTextBlobName, cancellationToken);
        return new Frame(
            viewport.Content.ToArray(), viewport.Details.ContentType,
            pageText?.Content.ToString(), overview?.Content.ToArray());
    }

    private async Task<BlobDownloadResult?> DownloadAsync(
        string name, CancellationToken cancellationToken)
    {
        try
        {
            var blob = container.GetBlobClient(name);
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
            return response.Value;
        }
        catch (RequestFailedException error) when (error.Status == 404)
        {
            return null;
        }
    }

    public async Task DeleteAsync(
        ScreenshotAddress address, CancellationToken cancellationToken)
    {
        foreach (var name in new[] { address.BlobName, address.OverviewBlobName, address.PageTextBlobName })
        {
            await container.GetBlobClient(name).DeleteIfExistsAsync(
                cancellationToken: cancellationToken);
        }
    }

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
