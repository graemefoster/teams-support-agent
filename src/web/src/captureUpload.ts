import { apiPost, apiRequest } from "./api";
import type { PendingCapture } from "./api";
import { captureFrame, requireTabCapture } from "./capture";
import { captureExtensionPage } from "./extension";
import type { ExtensionCapture } from "./extension";

/** Where a requested capture comes from: the local tab share or the browser extension. */
export type CaptureSource =
  | { kind: "screen"; video: HTMLVideoElement; stream: MediaStream }
  | { kind: "extension" };

/** Throws an abort when local sharing changed while a capture was in progress. */
function ensureCurrent(isCurrent: () => boolean): void {
  if (!isCurrent()) throw new DOMException("Sharing changed during capture", "AbortError");
}

/** Uploads one JPEG frame for a capture request, fenced to its sharing generation. */
function uploadFrame(pending: PendingCapture, frame: Blob, signal: AbortSignal): Promise<unknown> {
  return apiRequest(`/frames/${encodeURIComponent(pending.id)}`, {
    method: "POST",
    body: frame,
    headers: { "Content-Type": frame.type, "X-Capture-Generation": String(pending.generation) },
    signal,
  });
}

/** Uploads an extension capture with its page text, fenced to its sharing generation. */
function uploadPageFrame(pending: PendingCapture, capture: ExtensionCapture, signal: AbortSignal): Promise<unknown> {
  return apiPost(`/pageframes/${encodeURIComponent(pending.id)}`, { generation: pending.generation, ...capture }, signal);
}

/** Decodes a base64 string into a binary blob of the given content type. */
function base64Blob(base64: string, type: string): Blob {
  const binary = atob(base64);
  return new Blob([Uint8Array.from(binary, char => char.charCodeAt(0))], { type });
}

/** Encodes a blob as a data URL for the local "last capture" preview. */
async function blobDataUrl(blob: Blob): Promise<string> {
  const bytes = new Uint8Array(await blob.arrayBuffer());
  let binary = "";
  for (let offset = 0; offset < bytes.length; offset += 0x8000) {
    binary += String.fromCharCode(...bytes.subarray(offset, offset + 0x8000));
  }
  return `data:${blob.type};base64,${btoa(binary)}`;
}

/** Captures the shared tab's current frame and uploads it. */
async function sendScreenCapture(
  pending: PendingCapture,
  source: { video: HTMLVideoElement; stream: MediaStream },
  isCurrent: () => boolean,
  signal: AbortSignal,
): Promise<string> {
  const frame = await captureFrame(source.video, source.stream, signal);
  ensureCurrent(isCurrent);
  requireTabCapture(source.stream);
  await uploadFrame(pending, frame, signal);
  return blobDataUrl(frame);
}

/** Asks the browser extension for the selected page and uploads it, with page text only when allowed. */
async function sendExtensionCapture(pending: PendingCapture, isCurrent: () => boolean, signal: AbortSignal): Promise<string> {
  const capture = await captureExtensionPage(pending.pageTextAllowed);
  ensureCurrent(isCurrent);
  if (pending.pageTextAllowed) await uploadPageFrame(pending, capture, signal);
  else await uploadFrame(pending, base64Blob(capture.image, capture.contentType), signal);
  return `data:${capture.contentType};base64,${capture.image}`;
}

/**
 * Captures and uploads exactly one frame for a broker capture request.
 * Resolves to a data URL of the image sent, for the local preview.
 */
export async function sendCapture(
  pending: PendingCapture,
  source: CaptureSource,
  isCurrent: () => boolean,
  signal: AbortSignal,
): Promise<string> {
  const image = source.kind === "screen"
    ? await sendScreenCapture(pending, source, isCurrent, signal)
    : await sendExtensionCapture(pending, isCurrent, signal);
  ensureCurrent(() => isCurrent() && !signal.aborted);
  return image;
}
