import type { RefObject } from "react";
import type { ExtensionPage } from "./extension";
import type { CaptureStatus, ShareMode } from "./useSharing";

/** Props for {@link CapturePreview}. */
export interface CapturePreviewProps {
  video: RefObject<HTMLVideoElement | null>;
  mode: ShareMode;
  starting: boolean;
  sharedPage: ExtensionPage | null;
  captureStatus: CaptureStatus;
  lastImage: string | null;
}

/** The user-facing description of capture progress while sharing. */
export function captureStatusText(status: CaptureStatus): string {
  if (status === "capturing") return "Capturing…";
  if (status === "sent") return "Sent";
  return "Waiting for the support agent…";
}

/** Placeholder shown in the preview area when nothing is being shared. */
function IdlePlaceholder({ starting }: { starting: boolean }) {
  return (
    <div className="preview-placeholder"><span aria-hidden="true">▣</span>
      <h3>{starting ? "Waiting for permission…" : "Nothing shared yet"}</h3>
      <p>Choose a browser tab, or a BBC page through the browser extension. Windows and entire screens are not supported. No audio is captured.</p></div>
  );
}

/** The local live preview of a shared tab, or the shared extension page's title. */
function LivePreview({ video, mode, starting, sharedPage }: Omit<CapturePreviewProps, "captureStatus" | "lastImage">) {
  return (
    <div className={`preview ${mode === "screen" ? "has-stream" : ""}`}>
      <video ref={video} muted playsInline aria-label="Local preview of your shared browser tab" />
      {mode === "extension" && <div className="preview-placeholder"><h3>BBC page ready</h3><p>{sharedPage?.title}</p></div>}
      {mode === "none" && <IdlePlaceholder starting={starting} />}
      {mode === "screen" && <span className="preview-caption">Local preview · not a live video upload</span>}
    </div>
  );
}

/** Shows what is shared, the capture status, and the last image sent to the support agent. */
export function CapturePreview(props: CapturePreviewProps) {
  return (
    <>
      <LivePreview video={props.video} mode={props.mode} starting={props.starting} sharedPage={props.sharedPage} />
      {props.mode !== "none" && <p className="capture-status" role="status">{captureStatusText(props.captureStatus)}</p>}
      {props.lastImage && <figure className="last-capture">
        <img src={props.lastImage} alt="Last image sent to the support agent" />
        <figcaption>Last image sent · not live</figcaption></figure>}
    </>
  );
}
