import { afterEach, expect, it, vi } from "vitest";
import type { SupportSession } from "./api";
import { RETRY_DELAY_MS, watchSupportSession } from "./sessionWatcher";
import type { SessionListener } from "./sessionWatcher";

const session = (overrides: Partial<SupportSession> = {}): SupportSession => ({
  id: "session", status: "active", sharing: true, generation: 1, busy: false, ...overrides,
});

afterEach(() => {
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

/** A listener that records every callback. */
function recordingListener(revision = () => 0): SessionListener & { sessions: SupportSession[]; calls: string[] } {
  const sessions: SupportSession[] = [];
  const calls: string[] = [];
  return {
    sessions, calls, revision,
    lastSeen: () => sessions.at(-1) ?? null,
    onConnected: () => calls.push("connected"),
    onSession: next => { sessions.push(next); calls.push("session"); },
    onMissing: () => calls.push("missing"),
    onSignedOut: () => calls.push("signed-out"),
    onDisconnected: () => calls.push("disconnected"),
  };
}

/** Stubs fetch with queued responses, then holds the long poll open until aborted. */
function queueResponses(responses: (() => Response)[]) {
  const fetch = vi.fn((_url: string, init: RequestInit) => {
    const next = responses.shift();
    if (next) return Promise.resolve(next());
    return new Promise<Response>((_resolve, reject) => {
      init.signal?.addEventListener("abort", () => reject(new DOMException("Aborted", "AbortError")));
    });
  });
  vi.stubGlobal("fetch", fetch);
  return fetch;
}

const json = (body: unknown) => () => new Response(JSON.stringify(body), { status: 200 });
const status = (code: number) => () => new Response(null, { status: code });

it("loads the session once, then re-issues the capture-request long poll after each response", async () => {
  const pending = session({ pendingCapture: { id: "cap-1", generation: 1, pageTextAllowed: false } });
  const fetch = queueResponses([json(session()), status(204), json(pending)]);
  const listener = recordingListener();
  const abort = new AbortController();
  const watching = watchSupportSession(listener, abort.signal);
  await vi.waitFor(() => expect(fetch).toHaveBeenCalledTimes(4));
  abort.abort();
  await watching;

  const poll = "/api/capture-request?generation=1&sharing=true";
  expect(fetch.mock.calls.map(([url]) => url)).toEqual(["/api/session", poll, poll, poll]);
  expect(listener.sessions).toEqual([session(), pending]);
});

it("replaces responses begun before a local mutation with a fresh snapshot", async () => {
  let revision = 0;
  let release!: () => void;
  const stale = () => new Response(JSON.stringify(session({ sharing: false })), { status: 200 });
  const fetch = queueResponses([]);
  fetch.mockImplementationOnce(() => Promise.resolve(json(session())()))
    .mockImplementationOnce(() => new Promise(resolve => { release = () => resolve(stale()); }));
  const listener = recordingListener(() => revision);
  const abort = new AbortController();
  const watching = watchSupportSession(listener, abort.signal);
  await vi.waitFor(() => expect(fetch).toHaveBeenCalledTimes(2));
  revision++;
  release();
  await vi.waitFor(() => expect(fetch).toHaveBeenCalledTimes(3));
  abort.abort();
  await watching;

  expect(listener.sessions).toEqual([session()]);
  expect(fetch.mock.calls.map(([url]) => url)).toEqual(
    ["/api/session", "/api/capture-request?generation=1&sharing=true", "/api/session"]);
});

it("reports the last-seen generation and sharing state on each long poll", async () => {
  const fetch = queueResponses([json(session()), json(session({ sharing: false, generation: 3 }))]);
  const listener = recordingListener();
  const abort = new AbortController();
  const watching = watchSupportSession(listener, abort.signal);
  await vi.waitFor(() => expect(fetch).toHaveBeenCalledTimes(3));
  abort.abort();
  await watching;

  expect(fetch.mock.calls.map(([url]) => url)).toEqual([
    "/api/session",
    "/api/capture-request?generation=1&sharing=true",
    "/api/capture-request?generation=3&sharing=false",
  ]);
});

it.each([[401, "signed-out"], [404, "missing"]])("stops watching on %s", async (code, outcome) => {
  const fetch = queueResponses([status(code)]);
  const listener = recordingListener();
  await watchSupportSession(listener, new AbortController().signal);

  expect(listener.calls).toEqual([outcome]);
  expect(fetch).toHaveBeenCalledTimes(1);
});

it("backs off after a network failure before retrying", async () => {
  vi.useFakeTimers();
  const fetch = queueResponses([() => { throw new TypeError("offline"); }, json(session())]);
  const listener = recordingListener();
  const abort = new AbortController();
  const watching = watchSupportSession(listener, abort.signal);
  await vi.advanceTimersByTimeAsync(RETRY_DELAY_MS - 1);
  expect(fetch).toHaveBeenCalledTimes(1);
  await vi.advanceTimersByTimeAsync(1);
  abort.abort();
  await watching;

  expect(fetch.mock.calls.map(([url]) => url).slice(0, 2)).toEqual(["/api/session", "/api/session"]);
  expect(listener.calls.slice(0, 3)).toEqual(["disconnected", "connected", "session"]);
});
