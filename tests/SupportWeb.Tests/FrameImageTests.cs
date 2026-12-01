using StbImageWriteSharp;
using TeamsSupport.Web;

namespace SupportWeb.Tests;

public sealed class FrameImageTests
{
    [Fact]
    public void AcceptsAPngWithinBounds() =>
        Assert.True(FrameImage.IsAcceptedFrame(Png(1920, 10), "image/png"));

    [Fact]
    public void AcceptsAJpegWithinBounds() =>
        Assert.True(FrameImage.IsAcceptedFrame(Jpeg(64, 32), "image/jpeg"));

    [Fact]
    public void RejectsAnImageWhoseSignatureDoesNotMatchItsContentType() =>
        Assert.False(FrameImage.IsAcceptedFrame(Png(8, 8), "image/jpeg"));

    [Theory]
    [InlineData(1921, 10)]
    [InlineData(10, 1921)]
    public void RejectsAnImageLongerThanTheMaximumEdge(int width, int height) =>
        Assert.False(FrameImage.IsAcceptedFrame(Png(width, height), "image/png"));

    [Fact]
    public void RejectsTruncatedOrGarbageBytes()
    {
        Assert.False(FrameImage.IsAcceptedFrame(Png(8, 8)[..12], "image/png"));
        Assert.False(FrameImage.IsAcceptedFrame([0xFF, 0xD8, 0xFF, 0x00, 0x01], "image/jpeg"));
        Assert.False(FrameImage.IsAcceptedFrame([], "image/png"));
    }

    private static byte[] Png(int width, int height)
    {
        using var stream = new MemoryStream();
        new ImageWriter().WritePng(new byte[width * height * 4], width, height, ColorComponents.RedGreenBlueAlpha, stream);
        return stream.ToArray();
    }

    private static byte[] Jpeg(int width, int height)
    {
        using var stream = new MemoryStream();
        new ImageWriter().WriteJpg(new byte[width * height * 4], width, height, ColorComponents.RedGreenBlueAlpha, stream, 90);
        return stream.ToArray();
    }
}
