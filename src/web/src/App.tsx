import { useEffect, useState } from "react";
import { apiPost, describeError, isAbort, SignInRequired } from "./api";
import type { SupportSession } from "./api";
import { CapturePreview } from "./CapturePreview";
import { ErrorBanner, NoSessionPanel, SessionEndedPanel, SignInPanel } from "./SessionNotices";
import { SharingControls } from "./SharingControls";
import { useCaptureRequests } from "./useCaptureRequests";
import type { SharingController } from "./useSharing";
import { useSharing } from "./useSharing";
import type { ConnectionState } from "./useSupportSession";
import { useSupportSession } from "./useSupportSession";

const CONNECTION_LABELS: Record<ConnectionState, string> = {
  "connecting": "Connecting…",
  "connected": "Connected",
  "disconnected": "Disconnected · retrying",
  "no-session": "No support session",
  "signed-out": "Sign-in required",
  "ended": "Session ended",
};

/** Whether the page is still attached to a live support session. */
function isLive(connection: ConnectionState): boolean {
  return connection === "connecting" || connection === "connected" || connection === "disconnected";
}

/** Summarizes what this window and the session are sharing. */
function sharingSummary(sharing: SharingController, session: SupportSession | null): string {
  if (sharing.mode === "extension") return `Sharing: ${sharing.sharedPage?.title ?? "a BBC page"}`;
  if (sharing.mode === "screen") return "Sharing a browser tab";
  return session?.sharing ? "Sharing from another window" : "Not sharing";
}

/** Connection and sharing status, with a Stop control that also stops sharing from other windows. */
function StatusBar({ connection, summary, active, onStop }:
  { connection: ConnectionState; summary: string; active: boolean; onStop: () => void }) {
  return (
    <section className="status-bar" aria-label="Session status">
      <div role="status" aria-live="polite"><span className={`status-dot ${active ? "active" : ""}`} />
        <strong>{summary}</strong>{" · "}{CONNECTION_LABELS[connection]}</div>
      {active && <button className="stop-button" onClick={onStop}>■ Stop sharing</button>}
    </section>
  );
}

/** Stops local media whenever the page loses its live support session. */
function useReleaseWhenDetached(connection: ConnectionState, sharing: SharingController): void {
  useEffect(() => {
    if (!isLive(connection)) sharing.releaseLocal();
  }, [connection]);
}

/** The screen-sharing companion the support bot links to from Teams. */
export function App() {
  const [error, setError] = useState("");
  const [ending, setEnding] = useState(false);
  const support = useSupportSession();
  const live = isLive(support.connection) && support.session !== null;

  /** Shows a failure, switching to the sign-in state when the Easy Auth session expired. */
  function reportError(cause: unknown) {
    if (isAbort(cause)) return;
    if (cause instanceof SignInRequired) support.signOut();
    else setError(describeError(cause));
  }

  const sharing = useSharing({
    session: support.session,
    enabled: live,
    applySession: support.applySession,
    invalidate: support.invalidate,
    onError: reportError,
  });
  useCaptureRequests(support.session, sharing, reportError);
  useReleaseWhenDetached(support.connection, sharing);

  /** Stops sharing and deletes the support session, resuming the watch if the broker did not confirm. */
  async function endSession() {
    if (ending || !live) return;
    sharing.releaseLocal();
    support.end();
    setEnding(true);
    setError("");
    try {
      await sharing.serialize(async () => { await apiPost("/end"); });
    } catch (cause) {
      reportError(cause);
      if (!(cause instanceof SignInRequired)) support.retry();
    } finally {
      setEnding(false);
    }
  }

  return (
    <main className="shell">
      <header className="masthead">
        <div className="brand-mark" aria-hidden="true">S<span>↗</span></div>
        <div><p className="eyebrow">TEAMS SUPPORT · SCREEN SHARING</p><h1>Share your screen with support</h1>
          <p className="subtitle">Keep chatting in Teams. This window sends a screenshot only when the support agent asks.</p></div>
      </header>

      <StatusBar connection={support.connection} summary={sharingSummary(sharing, support.session)}
        active={live && (sharing.mode !== "none" || support.session?.sharing === true)}
        onStop={() => { void sharing.stopSharing(); }} />
      {error && <ErrorBanner message={error} onDismiss={() => setError("")} />}

      {support.connection === "signed-out" && <SignInPanel />}
      {support.connection === "no-session" && <NoSessionPanel onRetry={support.retry} />}
      {support.connection === "ended" && !ending && <SessionEndedPanel />}

      {live && <section className="panel capture-panel" aria-labelledby="capture-heading">
        <div className="section-heading"><div><p className="eyebrow">SCREEN CONTEXT</p><h2 id="capture-heading">You’re in control</h2></div>
          {support.session?.busy && <span className="pill" role="status">Working…</span>}</div>
        <CapturePreview video={sharing.video} mode={sharing.mode} starting={sharing.starting} sharedPage={sharing.sharedPage}
          captureStatus={sharing.captureStatus} lastImage={sharing.lastImage} />
        <SharingControls mode={sharing.mode} starting={sharing.starting} canStart={!support.session?.sharing}
          pages={sharing.pages} selectedPage={sharing.selectedPage}
          onShareScreen={() => { void sharing.startScreenShare(); }} onChoosePage={() => { void sharing.choosePage(); }}
          onSelectPage={sharing.selectPage} onSharePage={() => { void sharing.startPageShare(); }}
          onStop={() => { void sharing.stopSharing(); }} />
        <p className="privacy-note">Screenshots go only to the support agent, and only when it asks. They are not posted into your Teams chat. Page sharing also sends bounded page text; screenshots can include form values and embedded content.</p>
      </section>}

      <footer><p>No application-owned screenshot archive. End session stops sharing and deletes this support session.</p>
        <button className="text-button danger" disabled={!live || ending}
          onClick={() => { void endSession(); }}>{ending ? "Ending…" : "End session"}</button></footer>
    </main>
  );
}
