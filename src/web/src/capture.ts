export const MAX_FRAME_BYTES = 700 * 1024;
export const MAX_FRAME_EDGE = 1024;

export function frameDimensions(width: number, height: number): [number, number] {
  if (!Number.isFinite(width) || !Number.isFinite(height) || width <= 0 || height <= 0) {
    throw new Error("The shared screen has not produced a valid frame.");
  }
  const scale = Math.min(1, MAX_FRAME_EDGE / Math.max(width, height));
  return [Math.max(1, Math.round(width * scale)), Math.max(1, Math.round(height * scale))];
}

function liveTrack(stream: MediaStream, signal: AbortSignal): MediaStreamTrack {
  signal.throwIfAborted();
  const track = stream.getVideoTracks()[0];
  if (!track || track.readyState !== "live" || track.muted) {
    throw new Error("The shared screen is no longer producing frames. Start sharing again.");
  }
  return track;
}

function ensureVideo(video: HTMLVideoElement, signal: AbortSignal): void {
  signal.throwIfAborted();
  if (video.readyState < 2 || !Number.isFinite(video.currentTime) || video.videoWidth <= 0) {
    throw new Error("A fresh screen frame is unavailable. Keep the sharing window open and try again.");
  }
}

type ImageCaptureConstructor = new (track: MediaStreamTrack) => { grabFrame(): Promise<ImageBitmap> };

function grabTrackFrame(track: MediaStreamTrack, signal: AbortSignal): Promise<ImageBitmap> | undefined {
  const Constructor = (globalThis as { ImageCapture?: ImageCaptureConstructor }).ImageCapture;
  if (!Constructor) return undefined;
  return new Promise((resolve, reject) => {
    let settled = false;
    const cleanup = () => {
      clearTimeout(timeout);
      signal.removeEventListener("abort", abort);
    };
    const finish = (action: () => void) => {
      if (settled) return false;
      settled = true;
      cleanup();
      action();
      return true;
    };
    const abort = () => finish(() => reject(new DOMException("Capture canceled", "AbortError")));
    const timeout = window.setTimeout(() => {
      finish(() => reject(new Error("The shared screen did not produce a frame in time.")));
    }, 5000);
    signal.addEventListener("abort", abort, { once: true });
    try {
      new Constructor(track).grabFrame().then(
        bitmap => {
          if (!finish(() => resolve(bitmap))) bitmap.close();
        },
        error => finish(() => reject(error)),
      );
    } catch (error) {
      finish(() => reject(error));
    }
  });
}

function encodeJpeg(canvas: HTMLCanvasElement, quality: number, signal: AbortSignal): Promise<Blob | null> {
  return new Promise((resolve, reject) => {
    const cleanup = () => {
      clearTimeout(timeout);
      signal.removeEventListener("abort", abort);
    };
    const abort = () => {
      cleanup();
      reject(new DOMException("Capture canceled", "AbortError"));
    };
    const timeout = window.setTimeout(() => {
      cleanup();
      reject(new Error("Screenshot encoding paused. Keep the sharing window open and try again."));
    }, 2500);
    signal.addEventListener("abort", abort, { once: true });
    try {
      canvas.toBlob((blob) => { cleanup(); resolve(blob); }, "image/jpeg", quality);
    } catch (cause) {
      cleanup();
      reject(cause);
    }
  });
}

export async function captureFrame(
  video: HTMLVideoElement,
  stream: MediaStream,
  signal: AbortSignal,
): Promise<Blob> {
  const track = liveTrack(stream, signal);
  const canvas = document.createElement("canvas");
  let bitmap: ImageBitmap | undefined;
  try {
    const grabbed = grabTrackFrame(track, signal);
    if (grabbed) {
      try {
        bitmap = await grabbed;
      } catch (error) {
        if (error instanceof DOMException && error.name === "AbortError") throw error;
      }
    }
    if (bitmap) {
      liveTrack(stream, signal);
      [canvas.width, canvas.height] = frameDimensions(bitmap.width, bitmap.height);
      const context = canvas.getContext("2d", { alpha: false });
      if (!context) throw new Error("This browser cannot prepare a screenshot.");
      context.drawImage(bitmap, 0, 0, canvas.width, canvas.height);
    } else {
      ensureVideo(video, signal);
      if (typeof video.requestVideoFrameCallback !== "function") {
        throw new Error("Fresh-frame capture needs a current Edge or Chrome browser.");
      }
      await new Promise<void>((resolve, reject) => {
        let callback = 0;
        const cleanup = () => {
          clearTimeout(timeout);
          video.cancelVideoFrameCallback(callback);
          signal.removeEventListener("abort", abort);
        };
        const abort = () => {
          cleanup();
          reject(new DOMException("Capture canceled", "AbortError"));
        };
        const timeout = window.setTimeout(() => {
          cleanup();
          reject(new Error("The browser paused screen capture. Keep the sharing window open and try again."));
        }, 5000);
        signal.addEventListener("abort", abort, { once: true });
        callback = video.requestVideoFrameCallback(() => {
          cleanup();
          try {
            liveTrack(stream, signal);
            ensureVideo(video, signal);
            [canvas.width, canvas.height] = frameDimensions(video.videoWidth, video.videoHeight);
            const context = canvas.getContext("2d", { alpha: false });
            if (!context) throw new Error("This browser cannot prepare a screenshot.");
            context.drawImage(video, 0, 0, canvas.width, canvas.height);
            resolve();
          } catch (error) { reject(error); }
        });
      });
    }
    for (const quality of [0.88, 0.72, 0.55, 0.38]) {
      signal.throwIfAborted();
      const blob = await encodeJpeg(canvas, quality, signal);
      signal.throwIfAborted();
      if (blob && blob.type === "image/jpeg" && blob.size <= MAX_FRAME_BYTES) return blob;
    }
    throw new Error("This screen is too large to send safely. Share a smaller window and try again.");
  } finally {
    bitmap?.close();
    canvas.width = 0;
    canvas.height = 0;
  }
}
