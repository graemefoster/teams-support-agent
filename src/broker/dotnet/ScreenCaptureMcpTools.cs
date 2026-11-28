using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace TeamsSupport.Web;

[McpServerToolType]
public sealed class ScreenCaptureMcpTools(
    Broker broker,
    ILogger<ScreenCaptureMcpTools> logger)
{
    [McpServerTool(Name = "capture_shared_screen", ReadOnly = true)]
    [Description(
        "Captures one user-authorized screenshot from the active shared browser tab for the " +
        "specified support session and command, returning the image and deleting the ephemeral blob.")]
    public async Task<ImageContentBlock> CaptureSharedScreenAsync(
        [Description("Support session UUID.")] string sessionId,
        [Description("Authorized support command UUID.")] string commandId,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(sessionId, out _) || !Guid.TryParse(commandId, out _))
        {
            throw new ArgumentException("Valid sessionId and commandId UUIDs are required.");
        }

        var frame = await broker.CaptureAsync(sessionId, commandId, cancellationToken);
        await broker.AcknowledgeCaptureAsync(
            sessionId, commandId, frame.CaptureId, cancellationToken);
        logger.LogInformation(
            "mcp_capture_completed session={Session} command={Command} bytes={Bytes} content_type={ContentType}",
            sessionId, commandId, frame.Bytes.Length, frame.Type);

        return ImageContentBlock.FromBytes(frame.Bytes, frame.Type);
    }
}
