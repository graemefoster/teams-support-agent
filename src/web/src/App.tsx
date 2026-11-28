import { useEffect, useRef, useState } from "react";
import { Api, ApiError, redeemCompanion } from "./api";
import type { SupportSession } from "./api";
import { initializeAuth, SignInRequired, TeamsSignInError } from "./auth";
import type { AuthClient } from "./auth";
import { captureFrame, requestTabCapture, requireTabCapture, TabCaptureError } from "./capture";
import { getTeamsAuthToken, initializeTeams, isEmbedded, openCompanion } from "./teams";

const PAIR_STORAGE = "support.pendingPair";
const message = (error: unknown) => error instanceof Error ? error.message : "Something went wrong. Please try again.";

function initialPair(): string | null {
  const url = new URL(window.location.href);
  const query = url.searchParams.get("pair") ?? new URLSearchParams(url.hash.slice(1)).get("pair");
  if (query) return query;
  try { return sessionStorage.getItem(PAIR_STORAGE); } catch { return null; }
}

export function App() {
  const [auth, setAuth] = useState<AuthClient>();
  const [signedIn, setSignedIn] = useState(false);
  const [signingIn, setSigningIn] = useState(false);
  const [session, setSession] = useState<SupportSession | null>(null);
  const [connection, setConnection] = useState("Preparing secure sign-in");
  const [error, setError] = useState("");
  const [teams, setTeams] = useState(false);
  const [companion, setCompanion] = useState(false);
  const [sharing, setSharing] = useState(false);
  const [starting, setStarting] = useState(false);
  const [capturing, setCapturing] = useState(false);
  const [ending, setEnding] = useState(false);
  const [endComplete, setEndComplete] = useState(false);
  const [pair] = useState(initialPair);
  const api = useRef<Api | null>(null);
  const video = useRef<HTMLVideoElement>(null);
  const media = useRef<MediaStream | null>(null);
  const generation = useRef<number | null>(null);
  const epoch = useRef(0);
  const revision = useRef(0);
  const upload = useRef<AbortController | null>(null);
  const controls = useRef<Promise<void>>(Promise.resolve());
  const controlPending = useRef(0);
  const ended = useRef(false);
  const mounted = useRef(true);
  const paired = useRef(false);
  const transcript = useRef<HTMLDivElement>(null);
  const followTranscript = useRef(true);

  function stopLocal() {
    epoch.current++;
    revision.current++;
    upload.current?.abort();
    upload.current = null;
    for (const track of media.current?.getTracks() ?? []) track.stop();
    media.current = null;
    generation.current = null;
    if (video.current) video.current.srcObject = null;
    if (mounted.current) {
      setSharing(false);
      setStarting(false);
      setCapturing(false);
    }
  }

  function report(error: unknown) {
    if (!mounted.current || (error instanceof DOMException && error.name === "AbortError")) return;
    if (error instanceof SignInRequired) {
      stopLocal();
      setSignedIn(false);
      setConnection("Sign-in required");
    }
    setError(error instanceof SignInRequired && companion
      ? "This sharing window has expired. Return to Teams and open a fresh sharing link."
      : message(error));
  }

  function enqueueControl(action: () => Promise<void>): Promise<void> {
    controlPending.current++;
    revision.current++;
    const next = controls.current.catch(() => undefined).then(action);
    controls.current = next.finally(() => { controlPending.current--; });
    return controls.current;
  }

  useEffect(() => {
    mounted.current = true;
    void (async () => {
      const inTeams = await initializeTeams();
      if (mounted.current) setTeams(inTeams);
      try {
        let companionSession = false;
        if (!inTeams && pair) {
          if (mounted.current) {
            setCompanion(true);
            setConnection("Connecting secure sharing window");
          }
          try {
            await redeemCompanion(pair);
          } catch (cause) {
            if (mounted.current) {
              setConnection("Sharing link unavailable");
              setError(cause instanceof ApiError && (cause.status === 404 || cause.status === 410)
                ? "This sharing link is invalid, expired, or already used. Return to Teams and request a fresh link."
                : message(cause));
            }
            return;
          }
          companionSession = true;
          paired.current = true;
          const url = new URL(window.location.href);
          url.searchParams.delete("pair");
          url.hash = "";
          window.history.replaceState(null, "", url.href);
          try { sessionStorage.removeItem(PAIR_STORAGE); } catch { /* Storage may be blocked. */ }
        }
        const client = await initializeAuth(inTeams ? getTeamsAuthToken : undefined, companionSession);
        if (!mounted.current) return;
        api.current = new Api(client);
        setAuth(client);
        setCompanion(client.companion);
        setSignedIn(client.signedIn);
        setConnection(client.signedIn ? "Connecting" : "Not signed in");
        if (client.redirectError) setError("Redirect sign-in did not complete. Select Sign in to try again.");
      } catch (cause) {
        if (mounted.current) {
          setConnection("Configuration unavailable");
          report(cause);
        }
      }
    })();
    const onPageHide = () => stopLocal();
    window.addEventListener("pagehide", onPageHide);
    return () => {
      mounted.current = false;
      stopLocal();
      window.removeEventListener("pagehide", onPageHide);
    };
  }, []);

  useEffect(() => {
    if (!signedIn || !api.current) return;
    const client = api.current;
    const abort = new AbortController();
    let timer = 0;
    async function poll() {
      if (abort.signal.aborted || ended.current) return;
      let atRevision = revision.current;
      try {
        if (pair && !companion && !paired.current) {
          paired.current = true;
          try {
            await client.post("/pair", { pairingCode: pair }, abort.signal);
            const url = new URL(window.location.href);
            url.searchParams.delete("pair");
            window.history.replaceState(null, "", url.href);
            try { sessionStorage.removeItem(PAIR_STORAGE); } catch { /* Storage may be blocked in a host. */ }
          } catch (cause) {
            if (abort.signal.aborted) return;
            if (cause instanceof ApiError) {
              setError("This pairing link could not be redeemed. We’ll check for an existing session; otherwise open a fresh link from the Teams bot.");
            } else {
              if (cause instanceof SignInRequired) paired.current = false;
              report(cause);
            }
          }
        }
        if (controlPending.current === 0) {
          atRevision = revision.current;
          const next = await client.request<SupportSession>("/session", { signal: abort.signal });
          if (abort.signal.aborted || ended.current || revision.current !== atRevision) return;
          if (media.current && generation.current !== null &&
              (!next.sharing || next.generation !== generation.current)) {
            stopLocal();
            setError("Sharing was stopped or replaced in another window. Your local capture has stopped.");
          }
          setSession(next);
          setConnection("Connected · updates every second");
        }
      } catch (cause) {
        if (abort.signal.aborted || ended.current || atRevision !== revision.current) return;
        if (cause instanceof ApiError && cause.status === 404) {
          stopLocal();
          setSession(null);
          setConnection("Waiting for a paired Teams session");
        } else {
          setConnection("Disconnected · retrying");
          report(cause);
        }
      } finally {
        if (!abort.signal.aborted && !ended.current) timer = window.setTimeout(() => { void poll(); }, 1000);
      }
    }
    void poll();
    return () => { abort.abort(); clearTimeout(timer); };
  }, [signedIn, pair, companion]);

  useEffect(() => {
    const pending = session?.pendingCapture;
    if (!pending || !signedIn || ended.current || !api.current
      || controlPending.current > 0 || upload.current) return;
    if (!media.current || !video.current || !session.sharing || generation.current !== pending.generation) {
      setError(isEmbedded
        ? "A screen was requested. Keep the sharing browser in the foreground; this tab cannot capture."
        : "A screen was requested, but this window is not sharing. Start sharing here, then ask again.");
      return;
    }
    const controller = new AbortController();
    upload.current = controller;
    const atEpoch = epoch.current;
    const stream = media.current;
    const preview = video.current;
    const client = api.current;
    setCapturing(true);
    void (async () => {
      try {
        const frame = await captureFrame(preview, stream, controller.signal);
        if (atEpoch !== epoch.current || media.current !== stream) return;
        requireTabCapture(stream);
        await client.request(`/frames/${encodeURIComponent(pending.id)}`, {
          method: "POST",
          body: frame,
          headers: { "Content-Type": frame.type, "X-Capture-Generation": String(pending.generation) },
          signal: controller.signal,
        });
      } catch (cause) {
        if (cause instanceof TabCaptureError) await stopSharing();
        report(cause);
      }
      finally {
        if (upload.current === controller) {
          upload.current = null;
          if (mounted.current) setCapturing(false);
        }
      }
    })();
  }, [session, signedIn]);

  useEffect(() => {
    if (followTranscript.current && transcript.current) transcript.current.scrollTop = transcript.current.scrollHeight;
  }, [session?.events.length]);

  async function signIn(redirect = false) {
    if (!auth || signingIn) return;
    setSigningIn(true);
    setError("");
    try {
      if (redirect && pair) sessionStorage.setItem(PAIR_STORAGE, pair);
      await auth.signIn(redirect);
      setSignedIn(auth.signedIn);
      setConnection("Connecting");
    } catch (cause) {
      setError(cause instanceof TeamsSignInError
        ? cause.message
        : "Sign-in did not complete. Allow pop-ups, or use Sign in with redirect in the browser.");
    } finally { if (mounted.current) setSigningIn(false); }
  }

  async function launchCompanion() {
    if (!api.current || !signedIn) return;
    setError("");
    try {
      const handoff = await api.current.post<{ pairingCode: string }>("/handoff");
      await openCompanion(handoff.pairingCode);
    } catch (cause) {
      report(cause);
    }
  }

  async function startSharing() {
    if (isEmbedded || !api.current || !session || starting || media.current || ended.current) return;
    if (!navigator.mediaDevices?.getDisplayMedia) {
      setError("Screen capture is unavailable. Open this secure page in Edge or Chrome.");
      return;
    }
    const atEpoch = ++epoch.current;
    setStarting(true);
    setError("");
    try {
      // Keep the picker call directly on the user gesture, before any asynchronous work.
      const stream = await requestTabCapture();
      if (!mounted.current || atEpoch !== epoch.current) {
        stream.getTracks().forEach((track) => track.stop());
        return;
      }
      media.current = stream;
      stream.getVideoTracks()[0]?.addEventListener("ended", () => { void stopSharing(); }, { once: true });
      if (!video.current) throw new Error("The local preview is unavailable.");
      video.current.srcObject = stream;
      await video.current.play();
      await enqueueControl(async () => {
        if (atEpoch !== epoch.current || !api.current) return;
        const next = await api.current.post<SupportSession>("/sharing", { sharing: true });
        if (atEpoch !== epoch.current || !mounted.current) return;
        generation.current = next.generation;
        setSession(next);
        setSharing(true);
        setConnection("Connected · sharing on request");
      });
    } catch (cause) {
      if (atEpoch === epoch.current) {
        stopLocal();
        if (cause instanceof DOMException && cause.name === "NotAllowedError") {
          setError("Screen sharing was canceled or permission was denied. Nothing was shared.");
        } else {
          report(cause);
        }
      }
    } finally { if (mounted.current && atEpoch === epoch.current) setStarting(false); }
  }

  async function stopSharing() {
    stopLocal();
    setConnection("Local capture stopped");
    if (!api.current || !signedIn || ended.current) return;
    try {
      await enqueueControl(async () => {
        const next = await api.current!.post<SupportSession>("/sharing", { sharing: false });
        if (mounted.current && !ended.current) {
          setSession(next);
          setConnection("Connected · sharing stopped");
        }
      });
    } catch (cause) {
      report(cause);
      setConnection("Local capture stopped · server stop not confirmed");
    }
  }

  async function endSession() {
    if (ending || !api.current) return;
    stopLocal();
    ended.current = true;
    setEnding(true);
    setSession(null);
    setError("");
    setConnection("Ending session");
    try {
      await enqueueControl(async () => { await api.current!.post("/end"); });
      setEndComplete(true);
      setConnection("Session ended · open a new link in Teams to begin again");
    } catch (cause) {
      report(cause);
      setConnection("Local capture stopped · End Session not confirmed; retry below");
    } finally { if (mounted.current) setEnding(false); }
  }

  return (
    <main className="shell">
      <header className="masthead">
        <div className="brand-mark" aria-hidden="true">S<span>↗</span></div>
        <div><p className="eyebrow">YOUR TEAMS SUPPORT WORKSPACE</p><h1>Let’s work through it.</h1>
          <p className="subtitle">One conversation. A little more context when you need it.</p></div>
        <span className="host-badge">{teams ? "Teams live session" : isEmbedded ? "Embedded session" : "Browser companion"}</span>
      </header>

      <section className="status-bar" aria-label="Session controls">
        <div role="status" aria-live="polite"><span className={`status-dot ${sharing || session?.sharing ? "active" : ""}`} />
          {connection}</div>
        <button className="stop-button" onClick={() => { void stopSharing(); }}>■ Stop sharing</button>
      </section>
      {error && <div className="error-banner" role="alert"><span>{error}</span>
        <button aria-label="Dismiss error" onClick={() => setError("")}>×</button></div>}

      {!signedIn && !companion && <section className="sign-in-panel panel">
        <div><p className="eyebrow">PRIVATE BY DESIGN</p><h2>Sign in to your support session</h2>
          <p>Use your organization account. We connect only to this support conversation, not your other Teams chats.</p></div>
        <div className="auth-actions">
          <button className="primary" disabled={!auth || signingIn} onClick={() => { void signIn(); }}>
            {signingIn ? "Signing in…" : "Sign in"}</button>
          {!isEmbedded && <button className="text-button" disabled={!auth || signingIn} onClick={() => { void signIn(true); }}>
            Sign in with redirect</button>}
        </div>
      </section>}

      {!signedIn && companion && <section className="sign-in-panel panel">
        <div><p className="eyebrow">SHARING WINDOW NOT CONNECTED</p><h2>Open a fresh link from Teams</h2>
          <p>Return to the Teams support chat and send <strong>/share</strong>. Sharing links are single-use and expire quickly.</p></div>
      </section>}

      {isEmbedded && <section className="browser-notice panel">
        <div><h2>Open the secure capture window</h2>
          <p>This tab stays connected to your Teams identity. Screen capture opens separately and uses only the browser tab you choose.</p></div>
        <span className={`pill ${session?.sharing ? "sharing" : ""}`}>
          {session?.sharing ? "Sharing window connected" : "Not sharing"}
        </span>
        <div className="notice-actions">
          <button className="primary" disabled={!signedIn || !session} onClick={() => { void launchCompanion(); }}>
            Open sharing app ↗</button>
        </div>
      </section>}

      <div className={`workspace ${isEmbedded ? "embedded-workspace" : ""}`}>
        {!isEmbedded && <section className="panel capture-panel" aria-labelledby="capture-heading">
          <div className="section-heading"><div><p className="eyebrow">01 / SCREEN CONTEXT</p><h2 id="capture-heading">You’re in control</h2></div>
            <span className={`pill ${sharing ? "sharing" : ""}`}>{sharing ? "Sharing" : session?.sharing ? "Sharing elsewhere" : "Not sharing"}</span></div>
          <div className={`preview ${sharing || starting ? "has-stream" : ""}`}>
            <video ref={video} muted playsInline aria-label="Local preview of your shared browser tab" />
            {!sharing && !starting && <div className="preview-placeholder"><span aria-hidden="true">▣</span>
              <h3>Browser-tab sharing only</h3><p>Choose a browser tab. Windows and entire screens are not supported. No audio is captured.</p></div>}
            {starting && <span className="preview-caption">Waiting for tab permission and a live preview…</span>}
            {sharing && <span className="preview-caption">{capturing ? "Sending one requested screenshot…" : "Local preview · not a live video upload"}</span>}
          </div>
          <button className="primary wide" disabled={!signedIn || !session || sharing || starting || isEmbedded || !!session?.sharing || ended.current}
            onClick={() => { void startSharing(); }}>{starting ? "Starting…" : sharing ? "Tab sharing is on" : "Start sharing"}</button>
          <p className="privacy-note">Screenshots go only to the support agent over the secure back-channel when you request analysis in Teams. They are not posted into your Teams chat.</p>
          <div className="capture-tip"><strong>Keep this sharing window open</strong><p>You can return to Teams after sharing starts. The app sends one fresh screenshot only when you request analysis.</p></div>
        </section>}

        <section className="panel conversation-panel" aria-labelledby="conversation-heading">
          <div className="section-heading"><div><p className="eyebrow">02 / SHARED CONVERSATION</p><h2 id="conversation-heading">Support, in sync</h2></div>
            {session?.busy && <span className="pill" role="status">Working…</span>}</div>
          <div className="transcript" ref={transcript} role="log" aria-label="Support conversation" aria-live="polite" aria-relevant="additions"
            onScroll={() => {
              const element = transcript.current;
              if (element) followTranscript.current = element.scrollHeight - element.scrollTop - element.clientHeight < 60;
            }}>
            {!session?.events.length && <div className="empty-state"><span aria-hidden="true">✦</span>
              <h3>{session ? "Keep chatting in Teams" : "Your conversation will appear here"}</h3>
              <p>{session ? isEmbedded
                ? "Open the sharing app when screen context is needed, then send /analyze in Teams."
                : "Describe the problem in Teams, or share a browser tab here and send /analyze in Teams."
                : "Start a chat with the support bot in Teams, then open its secure sharing link."}</p></div>}
            {session?.events.map((event) => <article className={`message ${event.role}`} key={event.id}>
              <div className="message-meta"><strong>{event.role === "assistant" ? "Support agent" : event.role === "system" ? "Session update" : "You"}</strong>
                <span>{event.source === "teams" ? "From Teams" : event.source === "companion" ? "From sharing app" : "Support"}</span>
                <time dateTime={event.createdAt}>{new Date(event.createdAt).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" })}</time></div>
              <p>{event.text}</p></article>)}
          </div>
          <p className="conversation-note">Read-only transcript. Chat with the agent in Teams; screenshots use only the secure back-channel.</p>
        </section>
      </div>
      <footer><p>No application-owned screenshot archive. End Session deletes this app’s transcript; Teams and model-provider histories are separate.</p>
        <button className="text-button danger" disabled={!signedIn || ending || endComplete || (!session && !ended.current)}
          onClick={() => { void endSession(); }}>{ending ? "Ending…" : "End session"}</button></footer>
    </main>
  );
}
