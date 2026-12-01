import { createElement, isValidElement } from "react";
import type { ReactElement, ReactNode } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { App } from "./App";
import type { SupportSession } from "./api";

const extension = vi.hoisted(() => ({ request: vi.fn(), capture: vi.fn() }));
const hooks = vi.hoisted(() => ({
  active: false,
  cursor: 0,
  slots: [] as unknown[],
  dependencies: [] as (readonly unknown[] | undefined)[],
  effects: [] as { index: number; run: () => void | (() => void) }[],
  cleanups: [] as (void | (() => void))[],
}));

vi.mock("react", async importOriginal => {
  const actual = await importOriginal<typeof import("react")>();
  return {
    ...actual,
    useState(initial?: unknown) {
      if (!hooks.active) return actual.useState(initial);
      const index = hooks.cursor++;
      if (!(index in hooks.slots)) hooks.slots[index] = typeof initial === "function" ? initial() : initial;
      return [hooks.slots[index], (value: unknown) => {
        hooks.slots[index] = typeof value === "function" ? value(hooks.slots[index]) : value;
      }];
    },
    useRef(initial: unknown) {
      if (!hooks.active) return actual.useRef(initial);
      const index = hooks.cursor++;
      if (!(index in hooks.slots)) hooks.slots[index] = { current: initial };
      return hooks.slots[index];
    },
    useEffect(run: () => void | (() => void), dependencies?: readonly unknown[]) {
      if (!hooks.active) return actual.useEffect(run, dependencies);
      const index = hooks.cursor++;
      const previous = hooks.dependencies[index];
      if (!previous || !dependencies || dependencies.some((value, i) => !Object.is(value, previous[i]))) {
        hooks.effects.push({ index, run });
        hooks.dependencies[index] = dependencies;
      }
    },
  };
});

vi.mock("./extension", () => ({
  extensionRequest: extension.request,
  captureExtensionPage: extension.capture,
}));

type Reply = SupportSession | number;

const broker = {
  session: 200 as Reply,
  captureRequests: [] as Reply[],
  uploads: [] as { url: string; init: RequestInit }[],
  sharingHold: null as Promise<void> | null,
};

const activeSession = (overrides: Partial<SupportSession> = {}): SupportSession => ({
  id: "session", status: "active", sharing: false, generation: 1, busy: false, ...overrides,
});

/** Builds a broker response for a session body or a bare status code. */
function reply(value: Reply): Response {
  return typeof value === "number"
    ? new Response(null, { status: value })
    : new Response(JSON.stringify(value), { status: 200 });
}

/** A long poll that answers once a capture request is queued, or rejects when the page aborts it. */
function longPoll(signal: AbortSignal | null | undefined): Promise<Response> {
  return new Promise((resolve, reject) => {
    const timer = setInterval(() => {
      const next = broker.captureRequests.shift();
      if (next === undefined) return;
      clearInterval(timer);
      resolve(reply(next));
    }, 1);
    signal?.addEventListener("abort", () => {
      clearInterval(timer);
      reject(new DOMException("Aborted", "AbortError"));
    });
  });
}

/** A fake broker that serves the session, capture requests, sharing changes, and uploads. */
const fetchBroker = vi.fn(async (url: string, init: RequestInit) => {
  if (url === "/api/session") return reply(broker.session);
  if (url.startsWith("/api/capture-request?")) return longPoll(init.signal);
  if (url === "/api/sharing") {
    await broker.sharingHold;
    const sharing = JSON.parse(String(init.body)).sharing as boolean;
    broker.session = activeSession({ sharing, generation: 2 });
    return reply(broker.session);
  }
  broker.uploads.push({ url, init });
  return reply(204);
});

beforeEach(() => {
  broker.session = activeSession();
  broker.captureRequests = [];
  broker.uploads = [];
  broker.sharingHold = null;
  vi.stubGlobal("fetch", fetchBroker);
  vi.stubGlobal("location", { origin: "https://support.example" });
  vi.stubGlobal("window", { addEventListener: vi.fn(), removeEventListener: vi.fn() });
  extension.request.mockResolvedValue({ ok: true });
});

afterEach(() => {
  for (const cleanup of hooks.cleanups) if (typeof cleanup === "function") cleanup();
  Object.assign(hooks, { active: false, cursor: 0, slots: [], dependencies: [], effects: [], cleanups: [] });
  fetchBroker.mockClear();
  extension.request.mockReset();
  extension.capture.mockReset();
  vi.unstubAllGlobals();
});

/** Renders App once with the hook shim and runs any effects whose dependencies changed. */
function render() {
  hooks.active = true;
  hooks.cursor = 0;
  const tree = App();
  for (const { index, run } of hooks.effects.splice(0)) {
    const cleanup = hooks.cleanups[index];
    if (typeof cleanup === "function") cleanup();
    hooks.cleanups[index] = run();
  }
  return tree;
}

/** Re-renders until pending fetches and effects have settled. */
async function settle(): Promise<ReactElement> {
  for (let i = 0; i < 12; i++) {
    render();
    await new Promise(resolve => setTimeout(resolve, 0));
  }
  return render();
}

/** Expands hook-free presentational components into host elements so buttons can be found. */
function expand(node: ReactNode): ReactNode {
  if (Array.isArray(node)) return node.map(expand);
  if (!isValidElement<{ children?: ReactNode }>(node)) return node;
  if (typeof node.type === "function") return expand((node.type as (props: unknown) => ReactNode)(node.props));
  return { ...node, props: { ...node.props, children: expand(node.props.children) } };
}

/** The text content of a rendered node. */
function text(node: ReactNode): string {
  if (Array.isArray(node)) return node.map(text).join("");
  if (isValidElement<{ children?: ReactNode }>(node)) return text(node.props.children);
  return typeof node === "string" || typeof node === "number" ? String(node) : "";
}

/** Finds a button by its visible text. */
function button(tree: ReactNode, label: string): { disabled?: boolean; onClick: () => void } {
  const found = findButton(expand(tree), label);
  if (!found) throw new Error(`Button ${label} not found`);
  return found;
}

/** Depth-first search for a button whose text contains the label. */
function findButton(node: ReactNode, label: string): { disabled?: boolean; onClick: () => void } | undefined {
  if (Array.isArray(node)) return node.map(child => findButton(child, label)).find(Boolean);
  if (!isValidElement<{ children?: ReactNode; disabled?: boolean; onClick: () => void }>(node)) return undefined;
  if (node.type === "button" && text(node).includes(label)) return node.props;
  return findButton(node.props.children, label);
}

/** Delivers a message from the browser extension to the page's message listener. */
function extensionMessage(data: Record<string, unknown>) {
  const listener = vi.mocked(window.addEventListener).mock.calls.filter(([type]) => type === "message").at(-1)![1];
  (listener as (event: unknown) => void)({
    source: window, origin: "https://support.example", data: { source: "teams-support-extension", ...data },
  });
}

/** Starts sharing a BBC page as if the extension popup selected it. */
async function shareExtensionPage() {
  await settle();
  extensionMessage({ type: "select-page", page: { id: 7, title: "BBC Home", url: "https://www.bbc.com/" } });
  return settle();
}

it("sends every broker request with the session cookie and anti-forgery header", async () => {
  await shareExtensionPage();

  expect(fetchBroker).toHaveBeenCalledWith("/api/sharing", expect.anything());
  for (const [, init] of fetchBroker.mock.calls) {
    expect(init.credentials).toBe("same-origin");
    expect(new Headers(init.headers).get("X-Requested-With")).toBe("XMLHttpRequest");
  }
});

it("shows a sign-in link to Easy Auth when the session cookie has expired", async () => {
  broker.session = 401;
  const html = renderToStaticMarkup(await settle());

  expect(html).toContain('href="/.auth/login/aad?post_login_redirect_uri=/"');
  expect(html).toContain(">Sign in</a>");
  expect(html).not.toContain("Share a browser tab");
});

it("explains how to start a session when the user has none, and retries on request", async () => {
  broker.session = 404;
  const tree = await settle();

  expect(renderToStaticMarkup(tree)).toContain(
    "No support session yet. Send /share to the support bot in Teams, then refresh this page.");
  broker.session = activeSession();
  button(tree, "Refresh").onClick();
  const html = renderToStaticMarkup(await settle());
  expect(html).toContain("Share a browser tab");
  expect(html).not.toContain("No support session yet");
});

it("shows sharing controls and capture status without any transcript", async () => {
  const html = renderToStaticMarkup(await settle());

  expect(html).toContain("Share a browser tab");
  expect(html).toContain("Choose BBC page");
  expect(html).toContain("End session");
  expect(html).not.toContain('role="log"');
  expect(html).not.toContain("transcript");
  expect(html).not.toContain("<textarea");
});

it("keeps long-polling after a timeout and uploads a frame when a capture is requested", async () => {
  extension.capture.mockResolvedValue({ image: "aW1n", contentType: "image/jpeg", pageText: "" });
  await shareExtensionPage();
  broker.captureRequests = [204, activeSession({
    sharing: true, generation: 2, pendingCapture: { id: "cap-1", generation: 2, pageTextAllowed: false },
  })];
  const html = renderToStaticMarkup(await settle());

  const polls = fetchBroker.mock.calls.map(([url]) => url).filter(url => url.startsWith("/api/capture-request?"));
  expect(polls.length).toBeGreaterThanOrEqual(3);
  expect(polls[0]).toBe("/api/capture-request?generation=1&sharing=false");
  expect(polls.at(-1)).toBe("/api/capture-request?generation=2&sharing=true");
  const frames = broker.uploads.filter(({ url }) => url.startsWith("/api/frames/"));
  expect(frames).toHaveLength(1);
  const [upload] = frames;
  expect(upload.url).toBe("/api/frames/cap-1");
  expect(new Headers(upload.init.headers).get("X-Capture-Generation")).toBe("2");
  expect(extension.capture).toHaveBeenCalledExactlyOnceWith(false);
  expect(html).toContain("Sent");
  expect(html).toContain('src="data:image/jpeg;base64,aW1n"');
});

it("reports an expired capture request once without retrying it", async () => {
  extension.capture.mockResolvedValue({ image: "aW1n", overview: "b3Y=", contentType: "image/jpeg", pageText: "BBC" });
  const pending = activeSession({
    sharing: true, generation: 2, pendingCapture: { id: "cap-1", generation: 2, pageTextAllowed: true },
  });
  await shareExtensionPage();
  const serve = fetchBroker.getMockImplementation()!;
  fetchBroker.mockImplementation(async (url, init) => url.startsWith("/api/pageframes/") ? reply(404) : serve(url, init));
  broker.captureRequests = [pending, pending];
  const html = renderToStaticMarkup(await settle());
  fetchBroker.mockImplementation(serve);

  expect(html).toContain("This capture request expired. Send /analyse again.");
  expect(extension.capture).toHaveBeenCalledTimes(1);
});

it("stops local sharing when the broker reports that sharing stopped elsewhere", async () => {
  await shareExtensionPage();
  broker.session = activeSession({ sharing: false, generation: 2 });
  broker.captureRequests = [broker.session];
  const html = renderToStaticMarkup(await settle());

  expect(html).toContain("Sharing stopped (the support service restarted or sharing was stopped elsewhere).");
  expect(extension.request).toHaveBeenCalledWith("stop");
  expect(html).toContain("Not sharing");
});

it("stops a page-sharing start if the selected tab closes during the broker request", async () => {
  extension.request.mockImplementation(async (type: string) => type === "list"
    ? { ok: true, pages: [{ id: 1, title: "BBC", url: "https://www.bbc.com/" }] }
    : { ok: true });
  let release!: () => void;
  broker.sharingHold = new Promise(resolve => { release = resolve; });
  button(await settle(), "Choose BBC page").onClick();
  const share = button(await settle(), "Share selected page");
  expect(share.disabled).toBe(false);
  share.onClick();
  await settle();
  extensionMessage({ type: "status", ready: false });
  release();
  const html = renderToStaticMarkup(await settle());

  expect(html).toContain("Page sharing stopped");
  expect(html).toContain("Not sharing");
  const sharingBodies = fetchBroker.mock.calls.filter(([url]) => url === "/api/sharing").map(([, init]) => JSON.parse(String(init.body)));
  expect(sharingBodies).toEqual([{ sharing: true }, { sharing: false }]);
});

it("renders the initial page before the session loads", () => {
  const html = renderToStaticMarkup(createElement(App));
  expect(html).toContain("Connecting…");
  expect(html).toContain("End session");
});
