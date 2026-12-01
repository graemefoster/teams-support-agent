import { useEffect, useRef, useState } from "react";
import type { SupportSession } from "./api";
import { watchSupportSession } from "./sessionWatcher";

/** How this page currently relates to the broker and the user's support session. */
export type ConnectionState = "connecting" | "connected" | "disconnected" | "no-session" | "signed-out" | "ended";

/** The support session as last seen, plus controls for local mutations and lifecycle. */
export interface SupportSessionState {
  session: SupportSession | null;
  connection: ConnectionState;
  /** Shows a session returned by a local mutation and discards polls begun before it. */
  applySession(next: SupportSession): void;
  /** Discards any poll response begun before a local mutation that is about to start. */
  invalidate(): void;
  /** Stops watching because the Easy Auth session expired. */
  signOut(): void;
  /** Stops watching because the user ended the session. */
  end(): void;
  /** Starts watching again, for example after a support session was created in Teams. */
  retry(): void;
}

/** Loads the user's support session and keeps it current through the capture-request long poll. */
export function useSupportSession(): SupportSessionState {
  const [session, setSession] = useState<SupportSession | null>(null);
  const [connection, setConnection] = useState<ConnectionState>("connecting");
  const [attempt, setAttempt] = useState(0);
  const revision = useRef(0);
  const watcher = useRef<AbortController | null>(null);
  const lastSeen = useRef<SupportSession | null>(null);

  /** Records and shows the latest known session. */
  function showSession(next: SupportSession | null) {
    lastSeen.current = next;
    setSession(next);
  }

  useEffect(() => {
    const abort = new AbortController();
    watcher.current = abort;
    void watchSupportSession({
      revision: () => revision.current,
      lastSeen: () => lastSeen.current,
      onConnected: () => setConnection("connected"),
      onSession: showSession,
      onMissing: () => { showSession(null); setConnection("no-session"); },
      onSignedOut: () => setConnection("signed-out"),
      onDisconnected: () => setConnection("disconnected"),
    }, abort.signal);
    return () => abort.abort();
  }, [attempt]);

  /** Aborts the watcher and settles on a terminal connection state. */
  function stopWatching(state: ConnectionState) {
    watcher.current?.abort();
    revision.current++;
    setConnection(state);
  }

  return {
    session,
    connection,
    applySession(next) {
      revision.current++;
      showSession(next);
    },
    invalidate() { revision.current++; },
    signOut() { stopWatching("signed-out"); },
    end() {
      stopWatching("ended");
      showSession(null);
    },
    retry() {
      setConnection("connecting");
      setAttempt(value => value + 1);
    },
  };
}
