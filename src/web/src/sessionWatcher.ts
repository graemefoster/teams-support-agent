import { apiRequest, ApiError, SignInRequired } from "./api";
import type { SupportSession } from "./api";

/** Wait before retrying after a network failure. */
export const RETRY_DELAY_MS = 3000;
/** Wait before re-asking when the broker repeats a capture request this page has already seen. */
export const REPEAT_DELAY_MS = 1000;

/** Receives the outcome of each session and capture-request response. */
export interface SessionListener {
  /** The current local mutation revision; responses begun at an older revision are stale. */
  revision(): number;
  /** The session this page last saw, from a poll or a local mutation. */
  lastSeen(): SupportSession | null;
  /** A response arrived, so the broker is reachable. */
  onConnected(): void;
  /** A fresh session snapshot that is not older than the latest local mutation. */
  onSession(session: SupportSession): void;
  /** The user has no support session (404). */
  onMissing(): void;
  /** The Easy Auth session expired (401). */
  onSignedOut(): void;
  /** A transient failure; the watcher retries after {@link RETRY_DELAY_MS}. */
  onDisconnected(cause: unknown): void;
}

/** Resolves after `ms`, or as soon as `signal` aborts. */
export function pause(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise(resolve => {
    const done = () => {
      clearTimeout(timer);
      signal.removeEventListener("abort", done);
      resolve();
    };
    const timer = setTimeout(done, ms);
    signal.addEventListener("abort", done, { once: true });
  });
}

/** The long-poll path, telling the broker which generation and sharing state this page already has. */
export function captureRequestPath(seen: SupportSession): string {
  return `/capture-request?generation=${seen.generation}&sharing=${seen.sharing}`;
}

/**
 * Loads the session once, then long-polls `/capture-request` with the last-seen state until aborted, the
 * session disappears, or sign-in expires. Each response immediately re-issues the poll;
 * a response begun before a local mutation is discarded and replaced by a fresh snapshot.
 */
export async function watchSupportSession(listener: SessionListener, signal: AbortSignal): Promise<void> {
  let snapshot = true;
  let lastPendingId: string | undefined;
  while (!signal.aborted) {
    const revision = listener.revision();
    const seen = listener.lastSeen();
    const path = snapshot || !seen ? "/session" : captureRequestPath(seen);
    try {
      const next = await apiRequest<SupportSession>(path, { signal });
      if (signal.aborted) return;
      listener.onConnected();
      snapshot = listener.revision() !== revision;
      if (!next || snapshot) continue;
      listener.onSession(next);
      const repeated = next.pendingCapture !== undefined && next.pendingCapture.id === lastPendingId;
      lastPendingId = next.pendingCapture?.id;
      if (repeated) await pause(REPEAT_DELAY_MS, signal);
    } catch (cause) {
      if (signal.aborted) return;
      if (cause instanceof SignInRequired) return listener.onSignedOut();
      if (cause instanceof ApiError && cause.status === 404) return listener.onMissing();
      listener.onDisconnected(cause);
      await pause(RETRY_DELAY_MS, signal);
    }
  }
}
