using TeamsSupport.Web;

namespace SupportWeb.Tests;

internal sealed class MemoryScreenshotStore : IScreenshotStore
{
    public Dictionary<string, Frame> Frames { get; } = [];

    public Task SaveAsync(ScreenshotAddress address, Frame frame, CancellationToken cancellationToken)
    {
        Frames.Add(address.BlobName, frame);
        return Task.CompletedTask;
    }

    public Task<Frame> ReadAsync(ScreenshotAddress address, CancellationToken cancellationToken) =>
        Task.FromResult(Frames.TryGetValue(address.BlobName, out var frame)
            ? frame : throw ApiException.Missing());

    public Task DeleteAsync(ScreenshotAddress address, CancellationToken cancellationToken)
    {
        Frames.Remove(address.BlobName);
        return Task.CompletedTask;
    }

    public Task DeleteSessionAsync(Owner owner, CancellationToken cancellationToken)
    {
        var prefix = new ScreenshotAddress(owner, "", 0, "").SessionPrefix;
        foreach (var key in Frames.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
        {
            Frames.Remove(key);
        }
        return Task.CompletedTask;
    }

    public Task SweepAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
