import { useEffect, useRef, useState } from "react";
import type { RefObject } from "react";
import { ApiError, isAbort, postForSession, reportDiagnostic } from "./api";
import type { PendingCapture, SupportSession } from "./api";
import { requestTabCapture, TabCaptureError } from "./capture";
import { sendCapture } from "./captureUpload";
import type { CaptureSource } from "./captureUpload";
import { extensionRequest } from "./extension";
import type { ExtensionPage } from "./extension";

/** What this window is sharing: nothing, a browser tab via screen share, or a page via the extension. */
export type ShareMode = "none" | "screen" | "extension";

/** Progress of broker-requested captures while sharing. */
export type CaptureStatus = "idle" | "capturing" | "sent";

/** Dependencies the sharing controller needs from the page. */
export interface SharingOptions {
  session: SupportSession | null;
  /** Whether a live support session allows sharing to start. */
  enabled: boolean;
  applySession(next: SupportSession): void;
  invalidate(): void;
  onError(cause: unknown): void;
}

/** Local sharing state and the user's sharing actions. */
export interface SharingController {
  video: RefObject<HTMLVideoElement | null>;
  mode: ShareMode;
  starting: boolean;
  sharedPage: ExtensionPage | null;
  pages: ExtensionPage[] | null;
  selectedPage: string;
  captureStatus: CaptureStatus;
  lastImage: string | null;
  selectPage(id: string): void;
  startScreenShare(): Promise<void>;
  choosePage(): Promise<void>;
  startPageShare(): Promise<void>;
  stopSharing(): Promise<void>;
  /** Stops local media and in-flight work without telling the broker. */
  releaseLocal(): void;
  /** Whether this window currently owns sharing for a capture generation. */
  owns(generation: number): boolean;
  /** Whether an upload or a sharing mutation is in progress. */
  busy(): boolean;
  capture(pending: PendingCapture): void;
  /** Runs a broker mutation after any in-flight sharing mutation completes. */
  serialize(action: () => Promise<void>): Promise<void>;
}

/** Message shown when the broker reports that sharing ended or moved elsewhere. */
function fenceMessage(session: SupportSession): string {
  return session.sharing
    ? "Another window took over sharing. This window is no longer sharing."
    : "Sharing stopped (the support service restarted or sharing was stopped elsewhere). Choose the page again to resume.";
}

/** Whether a value received from the extension is a well-formed page. */
function isExtensionPage(value: unknown): value is ExtensionPage {
  const page = value as ExtensionPage | null;
  return typeof page?.id === "number" && typeof page.url === "string" && typeof page.title === "string";
}

/** Describes a capture failure for the broker diagnostics log. */
function failureDetail(pending: PendingCapture, cause: unknown): string {
  return `capture=${pending.id} error=${cause instanceof Error ? `${cause.name}: ${cause.message}` : String(cause)}`;
}

/**
 * Owns screen and extension sharing for this window: local media, generation fencing,
 * serialized sharing mutations, and broker-requested capture uploads.
 */
export function useSharing(options: SharingOptions): SharingController {
  const [mode, setMode] = useState<ShareMode>("none");
  const [starting, setStarting] = useState(false);
  const [sharedPage, setSharedPage] = useState<ExtensionPage | null>(null);
  const [pages, setPages] = useState<ExtensionPage[] | null>(null);
  const [selectedPage, setSelectedPage] = useState("");
  const [captureStatus, setCaptureStatus] = useState<CaptureStatus>("idle");
  const [lastImage, setLastImage] = useState<string | null>(null);
  const video = useRef<HTMLVideoElement | null>(null);
  const media = useRef<MediaStream | null>(null);
  const activeMode = useRef<ShareMode>("none");
  const extensionStarting = useRef(false);
  const generation = useRef<number | null>(null);
  const epoch = useRef(0);
  const upload = useRef<AbortController | null>(null);
  const controls = useRef<Promise<void>>(Promise.resolve());
  const controlsPending = useRef(0);
  const mounted = useRef(true);
  const latest = useRef(options);
  latest.current = options;

  /** Stops tracks, the extension, and uploads, and invalidates any in-progress start. */
  function releaseLocal() {
    epoch.current++;
    upload.current?.abort();
    upload.current = null;
    for (const track of media.current?.getTracks() ?? []) track.stop();
    media.current = null;
    if (activeMode.current === "extension" || extensionStarting.current) {
      extensionStarting.current = false;
      void extensionRequest("stop").catch(latest.current.onError);
    }
    activeMode.current = "none";
    generation.current = null;
    if (video.current) video.current.srcObject = null;
    if (mounted.current) resetLocalState();
  }

  /** Returns the visible sharing state to "not sharing". */
  function resetLocalState() {
    setMode("none");
    setStarting(false);
    setCaptureStatus("idle");
    setSharedPage(null);
    setLastImage(null);
    setPages(null);
  }

  /** Runs sharing mutations one at a time so Stop and End are never overtaken by a Start. */
  function enqueueControl(action: () => Promise<void>): Promise<void> {
    latest.current.invalidate();
    controlsPending.current++;
    const next = controls.current.catch(() => undefined).then(action);
    controls.current = next.finally(() => { controlsPending.current--; });
    return controls.current;
  }

  /** Tells the broker this window is sharing, and adopts the returned generation if still current. */
  function claimSharing(atEpoch: number, shareMode: ShareMode, page: ExtensionPage | null): Promise<void> {
    return enqueueControl(async () => {
      if (atEpoch !== epoch.current) return;
      const next = await postForSession("/sharing", { sharing: true });
      if (atEpoch !== epoch.current || !mounted.current) return;
      activeMode.current = shareMode;
      generation.current = next.generation;
      latest.current.applySession(next);
      setMode(shareMode);
      setSharedPage(page);
      setLastImage(null);
      setPages(null);
    });
  }

  /** Prompts for a browser tab and shows its local preview. */
  async function openScreenStream(atEpoch: number): Promise<boolean> {
    const stream = await requestTabCapture();
    if (!mounted.current || atEpoch !== epoch.current) {
      stream.getTracks().forEach(track => track.stop());
      return false;
    }
    media.current = stream;
    stream.getVideoTracks()[0]?.addEventListener("ended", () => { void stopSharing(); }, { once: true });
    if (!video.current) throw new Error("The local preview is unavailable.");
    video.current.srcObject = stream;
    await video.current.play();
    return true;
  }

  /** Shares a browser tab chosen in the display-media picker. */
  async function startScreenShare() {
    if (!latest.current.enabled || starting || media.current || activeMode.current !== "none") return;
    if (!navigator.mediaDevices?.getDisplayMedia) {
      latest.current.onError(new Error("Screen capture is unavailable. Open this page in Edge or Chrome."));
      return;
    }
    const atEpoch = ++epoch.current;
    setPages(null);
    setStarting(true);
    try {
      if (await openScreenStream(atEpoch)) await claimSharing(atEpoch, "screen", null);
    } catch (cause) {
      if (atEpoch !== epoch.current) return;
      releaseLocal();
      latest.current.onError(cause instanceof DOMException && cause.name === "NotAllowedError"
        ? new Error("Screen sharing was canceled or permission was denied. Nothing was shared.")
        : cause);
    } finally {
      if (mounted.current && atEpoch === epoch.current) setStarting(false);
    }
  }

  /** Lists the pages the browser extension can share. */
  async function choosePage() {
    if (!latest.current.enabled || starting || activeMode.current !== "none") return;
    setStarting(true);
    try {
      const result = await extensionRequest("list");
      if (!Array.isArray(result.pages)) throw new Error("The browser extension returned an invalid page list.");
      setPages(result.pages);
      setSelectedPage(result.pages[0] ? String(result.pages[0].id) : "");
    } catch (cause) {
      latest.current.onError(cause);
    } finally {
      if (mounted.current) setStarting(false);
    }
  }

  /** Shares a page through the extension, optionally asking the extension to select it first. */
  async function startExtensionShare(page: ExtensionPage, selectInExtension: boolean) {
    const atEpoch = ++epoch.current;
    extensionStarting.current = true;
    setStarting(true);
    try {
      if (selectInExtension) await extensionRequest("select", { tabId: page.id, url: page.url });
      if (atEpoch === epoch.current && mounted.current) await claimSharing(atEpoch, "extension", page);
    } catch (cause) {
      latest.current.onError(cause);
    } finally {
      extensionStarting.current = false;
      if (mounted.current && atEpoch === epoch.current) setStarting(false);
    }
  }

  /** Shares the page picked from the extension's page list. */
  async function startPageShare() {
    const page = pages?.find(item => String(item.id) === selectedPage);
    if (!page || !latest.current.enabled || starting || activeMode.current !== "none") return;
    await startExtensionShare(page, true);
  }

  /** Stops local sharing immediately, then tells the broker. */
  async function stopSharing() {
    releaseLocal();
    if (!latest.current.enabled) return;
    try {
      await enqueueControl(async () => {
        const next = await postForSession("/sharing", { sharing: false });
        if (mounted.current) latest.current.applySession(next);
      });
    } catch (cause) {
      latest.current.onError(cause);
    }
  }

  /** The local media or extension that a capture should read from. */
  function captureSource(): CaptureSource | null {
    if (activeMode.current === "extension") return { kind: "extension" };
    if (activeMode.current === "screen" && media.current && video.current) {
      return { kind: "screen", video: video.current, stream: media.current };
    }
    return null;
  }

  /** Captures and uploads one frame for a broker request, stopping sharing if the tab became invalid. */
  function capture(pending: PendingCapture) {
    const source = captureSource();
    if (!source) return;
    const controller = new AbortController();
    const atEpoch = epoch.current;
    upload.current = controller;
    setCaptureStatus("capturing");
    reportDiagnostic("capture_start",
      `capture=${pending.id} generation=${pending.generation} mode=${source.kind} page_text=${pending.pageTextAllowed}`);
    void sendCapture(pending, source, () => atEpoch === epoch.current, controller.signal)
      .then(image => {
        reportDiagnostic("capture_uploaded", `capture=${pending.id}`);
        if (mounted.current) {
          setLastImage(image);
          setCaptureStatus("sent");
        }
      })
      .catch(async cause => {
        reportDiagnostic("capture_failed", failureDetail(pending, cause));
        if (cause instanceof TabCaptureError) await stopSharing();
        if (mounted.current && !isAbort(cause)) setCaptureStatus("idle");
        latest.current.onError(cause instanceof ApiError && cause.status === 404
          ? new Error("This capture request expired. Send /analyse again.")
          : cause);
      })
      .finally(() => {
        if (upload.current === controller) upload.current = null;
      });
  }

  /** Handles the extension popup's page selection and its readiness updates. */
  function receiveExtensionMessage(event: MessageEvent) {
    if (event.source !== window || event.origin !== location.origin ||
        event.data?.source !== "teams-support-extension") return;
    if (event.data.type === "status" && event.data.ready !== true &&
        (activeMode.current === "extension" || extensionStarting.current)) {
      latest.current.onError(new Error("The selected page changed or was closed. Page sharing stopped."));
      void stopSharing();
    } else if (event.data.type === "select-page" && isExtensionPage(event.data.page) &&
        latest.current.enabled && !media.current && activeMode.current === "none") {
      void startExtensionShare(event.data.page, false);
    }
  }

  const messageHandler = useRef(receiveExtensionMessage);
  messageHandler.current = receiveExtensionMessage;
  const releaseHandler = useRef(releaseLocal);
  releaseHandler.current = releaseLocal;

  useEffect(() => {
    mounted.current = true;
    const onMessage = (event: MessageEvent) => messageHandler.current(event);
    const onPageHide = () => releaseHandler.current();
    window.addEventListener("message", onMessage);
    window.addEventListener("pagehide", onPageHide);
    return () => {
      mounted.current = false;
      releaseHandler.current();
      window.removeEventListener("message", onMessage);
      window.removeEventListener("pagehide", onPageHide);
    };
  }, []);

  useEffect(() => {
    const session = options.session;
    if (!session || activeMode.current === "none" || generation.current === null) return;
    if (session.sharing && session.generation === generation.current) return;
    releaseLocal();
    options.onError(new Error(fenceMessage(session)));
  }, [options.session]);

  return {
    video, mode, starting, sharedPage, pages, selectedPage, captureStatus, lastImage,
    selectPage: setSelectedPage,
    startScreenShare, choosePage, startPageShare, stopSharing, releaseLocal,
    owns: value => activeMode.current !== "none" && generation.current === value,
    busy: () => upload.current !== null || controlsPending.current > 0,
    capture,
    serialize: enqueueControl,
  };
}
