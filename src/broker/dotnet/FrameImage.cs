using StbImageSharp;

namespace TeamsSupport.Web;

/// <summary>
/// Validates uploaded screen frames from their image headers only, without decoding pixels,
/// using the managed StbImageSharp header reader.
/// </summary>
public static class FrameImage
{
    /// <summary>The longest edge, in pixels, accepted for a frame.</summary>
    public const int MaxEdge = 1920;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegSignature = [0xFF, 0xD8, 0xFF];

    /// <summary>
    /// Returns true when the bytes are a JPEG or PNG matching <paramref name="contentType"/>
    /// whose header reports dimensions between 1 and <see cref="MaxEdge"/> pixels.
    /// </summary>
    public static bool IsAcceptedFrame(byte[] image, string contentType) =>
        HasSignatureFor(image, contentType) && HasAcceptedDimensions(image);

    /// <summary>Checks the file signature against the declared JPEG or PNG content type.</summary>
    private static bool HasSignatureFor(byte[] image, string contentType) => contentType switch
    {
        "image/png" => image.AsSpan().StartsWith(PngSignature),
        "image/jpeg" => image.AsSpan().StartsWith(JpegSignature),
        _ => false,
    };

    /// <summary>Reads the header dimensions and checks both edges are within bounds.</summary>
    private static bool HasAcceptedDimensions(byte[] image)
    {
        using var stream = new MemoryStream(image, writable: false);
        var info = ImageInfo.FromStream(stream);
        return info is { Width: >= 1 and <= MaxEdge, Height: >= 1 and <= MaxEdge };
    }
}
