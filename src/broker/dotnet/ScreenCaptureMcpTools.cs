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
        "specified support session and command, returning the visible-area image, an optional " +
        "full-page overview and bounded page Markdown, and deleting the ephemeral blobs.")]
    public async Task<IEnumerable<ContentBlock>> CaptureSharedScreenAsync(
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
            "mcp_capture_completed session={Session} command={Command} bytes={Bytes} content_type={ContentType} overview={Overview} page_text_chars={PageTextChars}",
            sessionId, commandId, frame.Bytes.Length, frame.Type,
            frame.Overview is not null, frame.PageText?.Length ?? 0);

        List<ContentBlock> content = [ImageContentBlock.FromBytes(frame.Bytes, frame.Type)];
        if (frame.Overview is not null)
        {
            content.Add(ImageContentBlock.FromBytes(frame.Overview, frame.Type));
        }
        if (frame.PageText is not null)
        {
            content.Add(new TextContentBlock { Text = frame.PageText });
        }
        return content;
    }
}
