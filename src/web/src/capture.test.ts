import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { captureFrame, frameDimensions, MAX_FRAME_BYTES, requestTabCapture, TabCaptureError } from "./capture";

describe("requestTabCapture", () => {
  afterEach(() => vi.unstubAllGlobals());

  function selection(displaySurface?: string) {
    const track = { getSettings: () => ({ displaySurface }), stop: vi.fn() };
    const extraTrack = { stop: vi.fn() };
    const stream = {
      getVideoTracks: () => [track],
      getTracks: () => [track, extraTrack],
    } as unknown as MediaStream;
    const picker = vi.fn().mockResolvedValue(stream);
    vi.stubGlobal("navigator", { mediaDevices: { getDisplayMedia: picker } });
    return { stream, track, extraTrack, picker };
  }

  it("opens the tab-preferred picker immediately and accepts a verified browser tab", async () => {
    const { stream, picker, track } = selection("browser");
    const pending = requestTabCapture();
    expect(picker).toHaveBeenCalledExactlyOnceWith({
      video: { displaySurface: "browser" },
      audio: false,
      monitorTypeSurfaces: "exclude",
      selfBrowserSurface: "exclude",
      surfaceSwitching: "exclude",
    });
    await expect(pending).resolves.toBe(stream);
    expect(track.stop).not.toHaveBeenCalled();
  });

  it.each(["window", "monitor", undefined])("stops every track and rejects surface %s", async surface => {
    const { track, extraTrack } = selection(surface);
    await expect(requestTabCapture()).rejects.toBeInstanceOf(TabCaptureError);
    expect(track.stop).toHaveBeenCalledOnce();
    expect(extraTrack.stop).toHaveBeenCalledOnce();
  });
});

describe("frameDimensions", () => {
  it.each([
    [3840, 2160, 1024, 576],
    [1200, 3000, 410, 1024],
    [1280, 720, 1024, 576],
    [1, 9000, 1, 1024],
  ])("bounds %i × %i without upscaling", (width, height, expectedWidth, expectedHeight) => {
    expect(frameDimensions(width, height)).toEqual([expectedWidth, expectedHeight]);
  });

  it.each([0, -1, Number.NaN, Number.POSITIVE_INFINITY])("rejects invalid dimension %s", (dimension) => {
    expect(() => frameDimensions(dimension, 100)).toThrow("valid frame");
    expect(() => frameDimensions(100, dimension)).toThrow("valid frame");
  });
});

describe("captureFrame", () => {
  let onFrame: () => void;
  let draw: ReturnType<typeof vi.fn>;
  let canvas: { width: number; height: number; getContext: ReturnType<typeof vi.fn>; toBlob: ReturnType<typeof vi.fn> };
  let video: HTMLVideoElement;
  let stream: MediaStream;
  let track: { readyState: string; muted: boolean; getSettings: () => MediaTrackSettings; stop: ReturnType<typeof vi.fn> };
  let settings: MediaTrackSettings;
  let controller: AbortController;
  let visibility: string;

  beforeEach(() => {
    vi.useFakeTimers();
    controller = new AbortController();
    visibility = "visible";
    settings = { displaySurface: "browser" };
    track = { readyState: "live", muted: false, getSettings: () => settings, stop: vi.fn() };
    stream = { getVideoTracks: () => [track], getTracks: () => [track] } as unknown as MediaStream;
    draw = vi.fn();
    canvas = {
      width: 0, height: 0,
      getContext: vi.fn(() => ({ drawImage: draw })),
      toBlob: vi.fn((callback: BlobCallback) => callback(new Blob(["jpeg"], { type: "image/jpeg" }))),
    };
    video = {
      readyState: 2, videoWidth: 3840, videoHeight: 2160, currentTime: 1,
      requestVideoFrameCallback: vi.fn((callback: () => void) => { onFrame = callback; return 7; }),
      cancelVideoFrameCallback: vi.fn(),
    } as unknown as HTMLVideoElement;
    vi.stubGlobal("window", { setTimeout, clearTimeout });
    vi.stubGlobal("document", { get visibilityState() { return visibility; }, createElement: vi.fn(() => canvas) });
    vi.stubGlobal("ImageCapture", undefined);
  });
  afterEach(() => { vi.unstubAllGlobals(); vi.useRealTimers(); });

  it("draws exactly one fresh frame then clears the canvas", async () => {
    const pending = captureFrame(video, stream, controller.signal);
    expect(draw).not.toHaveBeenCalled();
    onFrame();
    const frame = await pending;
    expect(frame.type).toBe("image/jpeg");
    expect(draw).toHaveBeenCalledExactlyOnceWith(video, 0, 0, 1024, 576);
    expect(canvas.width).toBe(0);
    expect(canvas.height).toBe(0);
  });

  it.each(["window", "monitor", undefined])("refuses surface %s before drawing or encoding", async surface => {
    settings.displaySurface = surface;
    await expect(captureFrame(video, stream, controller.signal)).rejects.toBeInstanceOf(TabCaptureError);
    expect(track.stop).toHaveBeenCalledOnce();
    expect(draw).not.toHaveBeenCalled();
    expect(canvas.toBlob).not.toHaveBeenCalled();
  });

  it("rejects a surface change while waiting for the frame", async () => {
    const pending = captureFrame(video, stream, controller.signal);
    settings.displaySurface = "window";
    onFrame();
    await expect(pending).rejects.toBeInstanceOf(TabCaptureError);
    expect(track.stop).toHaveBeenCalledOnce();
    expect(draw).not.toHaveBeenCalled();
    expect(canvas.toBlob).not.toHaveBeenCalled();
  });

  it("discards a frame if the surface changes during encoding", async () => {
    let encode: BlobCallback = () => undefined;
    canvas.toBlob.mockImplementation((callback: BlobCallback) => { encode = callback; });
    const pending = captureFrame(video, stream, controller.signal);
    onFrame();
    await Promise.resolve();
    settings.displaySurface = "monitor";
    encode(new Blob(["jpeg"], { type: "image/jpeg" }));
    await expect(pending).rejects.toBeInstanceOf(TabCaptureError);
    expect(track.stop).toHaveBeenCalledOnce();
    expect(canvas.width).toBe(0);
    expect(canvas.height).toBe(0);
  });

  it("times out instead of drawing a stale preview", async () => {
    const pending = captureFrame(video, stream, controller.signal);
    const assertion = expect(pending).rejects.toThrow("paused screen capture");
    await vi.advanceTimersByTimeAsync(5000);
    await assertion;
    expect(draw).not.toHaveBeenCalled();
    expect(video.cancelVideoFrameCallback).toHaveBeenCalledWith(7);
  });

  it("aborts a pending frame without drawing or encoding", async () => {
    const pending = captureFrame(video, stream, controller.signal);
    controller.abort();
    await expect(pending).rejects.toMatchObject({ name: "AbortError" });
    expect(draw).not.toHaveBeenCalled();
    expect(canvas.toBlob).not.toHaveBeenCalled();
  });

  it("allows a fresh frame while the sharing window is in the background", async () => {
    const pending = captureFrame(video, stream, controller.signal);
    visibility = "hidden";
    onFrame();
    await expect(pending).resolves.toBeInstanceOf(Blob);
    expect(draw).toHaveBeenCalledOnce();
  });

  it("captures directly from the live track when ImageCapture is available", async () => {
    const bitmap = { width: 1280, height: 720, close: vi.fn() } as unknown as ImageBitmap;
    const grabFrame = vi.fn().mockResolvedValue(bitmap);
    vi.stubGlobal("ImageCapture", class {
      constructor(readonly input: MediaStreamTrack) {}
      grabFrame = grabFrame;
    });
    visibility = "hidden";
    const frame = await captureFrame(video, stream, controller.signal);
    expect(frame.type).toBe("image/jpeg");
    expect(grabFrame).toHaveBeenCalledOnce();
    expect(draw).toHaveBeenCalledWith(bitmap, 0, 0, 1024, 576);
    expect(bitmap.close).toHaveBeenCalledOnce();
    expect(video.requestVideoFrameCallback).not.toHaveBeenCalled();
  });

  it("rejects tracks stopped after the request", async () => {
    const pending = captureFrame(video, stream, controller.signal);
    track.readyState = "ended";
    onFrame();
    await expect(pending).rejects.toThrow("no longer producing frames");
    expect(draw).not.toHaveBeenCalled();
  });

  it("never substitutes a timer fallback for the frame API", async () => {
    Object.assign(video, { requestVideoFrameCallback: undefined });
    await expect(captureFrame(video, stream, controller.signal)).rejects.toThrow("current Edge or Chrome");
    expect(draw).not.toHaveBeenCalled();
  });

  it("reduces JPEG quality when necessary without recapturing", async () => {
    canvas.toBlob.mockImplementationOnce((callback: BlobCallback) => callback(new Blob([new Uint8Array(MAX_FRAME_BYTES + 1)], { type: "image/jpeg" })));
    const pending = captureFrame(video, stream, controller.signal);
    onFrame();
    await pending;
    expect(canvas.toBlob).toHaveBeenCalledTimes(2);
    expect(canvas.toBlob.mock.calls.map((call) => call[2])).toEqual([0.88, 0.72]);
    expect(draw).toHaveBeenCalledTimes(1);
  });

  it("refuses an oversized frame after bounded encoding attempts", async () => {
    const oversized = new Blob([new Uint8Array(MAX_FRAME_BYTES + 1)], { type: "image/jpeg" });
    canvas.toBlob.mockImplementation((callback: BlobCallback) => callback(oversized));
    const pending = captureFrame(video, stream, controller.signal);
    onFrame();
    await expect(pending).rejects.toThrow("too large");
    expect(canvas.toBlob).toHaveBeenCalledTimes(4);
    expect(canvas.width).toBe(0);
  });

  it("rejects a late encoding result after Stop", async () => {
    let encode: BlobCallback = () => undefined;
    canvas.toBlob.mockImplementation((callback: BlobCallback) => { encode = callback; });
    const pending = captureFrame(video, stream, controller.signal);
    onFrame();
    await Promise.resolve();
    controller.abort();
    await expect(pending).rejects.toMatchObject({ name: "AbortError" });
    expect(canvas.width).toBe(0);
    encode(new Blob(["late"], { type: "image/jpeg" }));
    expect(canvas.width).toBe(0);
  });
});
