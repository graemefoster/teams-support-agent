import { createElement, isValidElement } from "react";
import type { ReactNode } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { afterEach, expect, it, vi } from "vitest";
import { App } from "./App";
import { ApiError } from "./api";
import type { SupportSession } from "./api";

const teams = vi.hoisted(() => ({ embedded: false, initialized: true }));
const client = vi.hoisted(() => ({ post: vi.fn(), request: vi.fn(), redeem: vi.fn() }));
const extension = vi.hoisted(() => ({ request: vi.fn(), capture: vi.fn() }));
const hooks = vi.hoisted(() => ({
  active: false,
  cursor: 0,
  slots: [] as unknown[],
  dependencies: [] as (readonly unknown[] | undefined)[],
  effects: [] as { index: number; run: () => void | (() => void) }[],
  cleanups: [] as (void | (() => void))[],
}));

// Exercise callbacks and effect transitions in Node without adding a browser renderer.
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

vi.mock("./api", async importOriginal => ({
  ...await importOriginal<typeof import("./api")>(),
  Api: class { post = client.post; request = client.request; },
  redeemCompanion: client.redeem,
}));

vi.mock("./auth", async importOriginal => ({
  ...await importOriginal<typeof import("./auth")>(),
  initializeAuth: vi.fn(async () => ({
    signedIn: true,
    companion: !teams.embedded,
    signIn: vi.fn(async () => undefined),
    token: vi.fn(async () => "test-token"),
    redeemToken: vi.fn(async () => "test-token"),
  })),
}));

vi.mock("./teams", () => ({
  get isEmbedded() { return teams.embedded; },
  initializeTeams: vi.fn(async () => teams.embedded && teams.initialized),
  getTeamsAuthToken: vi.fn(),
  openCompanion: vi.fn(),
}));

vi.mock("./extension", () => ({
  extensionRequest: extension.request,
  captureExtensionPage: extension.capture,
  setExtensionReporter: () => undefined,
}));

afterEach(() => {
  for (const cleanup of hooks.cleanups) if (typeof cleanup === "function") cleanup();
  hooks.active = false;
  hooks.cursor = 0;
  hooks.slots = [];
  hooks.dependencies = [];
  hooks.effects = [];
  hooks.cleanups = [];
  client.post.mockReset();
  client.request.mockReset();
  client.redeem.mockReset();
  extension.request.mockReset();
  extension.capture.mockReset();
  teams.embedded = false;
  teams.initialized = true;
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

const sharingSession = (): SupportSession => ({
  id: "session", status: "active", sharing: true, generation: 1, events: [], busy: false,
});
function mount(session: SupportSession, embedded = true, href = "https://support.example/") {
  teams.embedded = embedded;
  vi.useFakeTimers();
  vi.stubGlobal("window", {
    location: { href }, setTimeout, clearTimeout,
    history: {
      replaceState: vi.fn((_state: unknown, _unused: string, replacement: string) => {
        const next = new URL(replacement, window.location.href);
        if (next.origin !== new URL(window.location.href).origin) {
          throw new DOMException("History URL must be same-origin", "SecurityError");
        }
        window.location.href = next.href;
      }),
    },
    addEventListener: vi.fn(), removeEventListener: vi.fn(),
  });
  client.request.mockResolvedValue(session);
  hooks.active = true;
}

it.each(["/", "//"])("connects after redeeming a card link with pathname %s", async path => {
  const session = sharingSession();
  mount(session, false, `https://support.example${path}#pair=session.synthetic-code`);
  client.redeem.mockResolvedValue(session);
  const tree = await settle();

  expect(client.redeem).toHaveBeenCalledExactlyOnceWith("session.synthetic-code", "test-token");
  expect(window.location.href).toBe(`https://support.example${path}`);
  expect(client.request).toHaveBeenCalledWith("/session", expect.anything());
  expect(renderToStaticMarkup(tree)).not.toContain("Sharing link unavailable");
  expect(renderToStaticMarkup(tree)).not.toContain("This sharing link is invalid");
});

it.each([
  [404, "This sharing link is invalid, expired, or already used."],
  [500, "The support service could not complete the request."],
])("reports redemption status %s accurately", async (status, expected) => {
  mount(sharingSession(), false, "https://support.example/#pair=session.synthetic-code");
  client.redeem.mockRejectedValue(new ApiError(Number(status)));
  const tree = await settle();

  expect(renderToStaticMarkup(tree)).toContain(expected);
  expect(client.request).not.toHaveBeenCalled();
  if (status === 500) {
    expect(renderToStaticMarkup(tree)).not.toContain("This sharing link is invalid");
    expect(renderToStaticMarkup(tree)).not.toContain("SHARING LINK EXPIRED");
  }
});
function render() {
  hooks.cursor = 0;
  const tree = App();
  for (const { index, run } of hooks.effects.splice(0)) {
    const cleanup = hooks.cleanups[index];
    if (typeof cleanup === "function") cleanup();
    hooks.cleanups[index] = run();
  }
  return tree;
}
async function settle() {
  for (let i = 0; i < 10; i++) {
    render();
    await Promise.resolve();
  }
  return render();
}
function pageSharingButton(tree: ReactNode, label: string): { disabled: boolean; onClick: () => void } {
  if (Array.isArray(tree)) {
    for (const child of tree) {
      try { return pageSharingButton(child, label); } catch { /* Search siblings. */ }
    }
  } else if (isValidElement<{ children?: ReactNode; disabled: boolean; onClick: () => void }>(tree)) {
    if (tree.type === "button" && tree.props.children === label) return tree.props;
    return pageSharingButton(tree.props.children, label);
  }
  throw new Error("Page sharing button not found");
}

it("stops a page-sharing start if the selected tab navigates during the broker request", async () => {
  const session = { ...sharingSession(), sharing: false };
  mount(session, false);
  vi.stubGlobal("location", { origin: "https://support.example" });
  extension.request.mockImplementation(async (type: string) => type === "list"
    ? { ok: true, pages: [{ id: 1, title: "BBC", url: "https://www.bbc.com/" }] }
    : { ok: true });
  let finish!: (value: SupportSession) => void;
  client.post.mockImplementation((_path, body) => body.sharing
    ? new Promise<SupportSession>(resolve => { finish = resolve; })
    : Promise.resolve(session));
  await settle();
  const listeners = vi.mocked(window.addEventListener).mock.calls
    .filter(([type]) => type === "message")
    .map(([, listener]) => listener as (event: unknown) => void);
  const status = (ready: boolean) => listeners.at(-1)!({
    source: window, origin: "https://support.example",
    data: { source: "teams-support-extension", type: "status", ready },
  });
  const choose = pageSharingButton(await settle(), "Choose BBC page");
  choose.onClick();
  const button = pageSharingButton(await settle(), "Share selected page");
  expect(button.disabled).toBe(false);
  button.onClick();
  await settle();
  expect(client.post).toHaveBeenCalledWith("/sharing", { sharing: true });
  status(false);
  finish(sharingSession());
  await settle();
  const tree = await settle();
  expect(client.post).toHaveBeenCalledWith("/sharing", { sharing: false });
  expect(renderToStaticMarkup(tree)).toContain("Page sharing stopped");
});

it("keeps capture controls and a read-only transcript, with no browser command UI", () => {
  vi.stubGlobal("window", { location: { href: "https://support.example/" } });
  const html = renderToStaticMarkup(createElement(App));
  expect(html).toContain("Share a browser tab");
  expect(html).toContain("Not sharing");
  expect(html).not.toContain("Stop sharing");
  expect(html).toContain("End session");
  expect(html).toContain('aria-label="Support conversation"');
  expect(html).toContain("Read-only transcript.");
  expect(html).not.toContain("Send screenshot to Teams");
  expect(html).toContain("They are not posted into your Teams chat.");
  expect(html).not.toContain("<textarea");
  expect(html).not.toContain("<form");
  expect(html).not.toMatch(/<button\b[^>]*>[^<]*Send message/);
  expect(html).not.toContain("Analyze screen");
});

it("renders the Teams tab as a launcher and transcript without capture controls", () => {
  teams.embedded = true;
  vi.stubGlobal("window", { location: { href: "https://support.example/" } });
  const html = renderToStaticMarkup(createElement(App));
  expect(html).toContain("Open sharing app");
  expect(html).not.toContain("Send screenshot to Teams");
  expect(html).toContain("This tab stays connected to your Teams identity.");
  expect(html).toContain('aria-label="Support conversation"');
  expect(html).not.toContain("Share a browser tab");
  expect(html).not.toContain('aria-label="Local preview of your shared browser tab"');
});

it.each([true, false])("ignores legacy screenshot-post requests (embedded=%s)", async embedded => {
  const legacySession = {
    ...sharingSession(),
    graphPostRequest: { id: "legacy-request", status: "pending", expiresAt: Date.now() + 60_000, generation: 1 },
  };
  mount(legacySession, embedded);
  const tree = await settle();

  expect(client.post).not.toHaveBeenCalled();
  expect(renderToStaticMarkup(tree)).not.toContain("Send screenshot to Teams");
  expect(renderToStaticMarkup(tree)).toContain("screenshots use only the secure back-channel");
});

function buttonByAriaLabel(tree: ReactNode, label: string): { onClick: () => void } {
  if (Array.isArray(tree)) {
    for (const child of tree) {
      try { return buttonByAriaLabel(child, label); } catch { /* Search siblings. */ }
    }
  } else if (isValidElement<{ children?: ReactNode; "aria-label"?: string; onClick: () => void }>(tree)) {
    if (tree.type === "button" && tree.props["aria-label"] === label) return tree.props;
    return buttonByAriaLabel(tree.props.children, label);
  }
  throw new Error(`Button ${label} not found`);
}

it("starts BBC page sharing when the extension popup selects a page", async () => {
  const session = { ...sharingSession(), sharing: false };
  mount(session, false);
  vi.stubGlobal("location", { origin: "https://support.example" });
  extension.request.mockResolvedValue({ ok: true });
  client.post.mockResolvedValue({ ...session, sharing: true, generation: 2 });
  await settle();
  const listeners = vi.mocked(window.addEventListener).mock.calls
    .filter(([type]) => type === "message")
    .map(([, listener]) => listener as (event: unknown) => void);
  listeners.at(-1)!({
    source: window,
    origin: "https://support.example",
    data: {
      source: "teams-support-extension",
      type: "select-page",
      page: { id: 7, title: "BBC Home", url: "https://www.bbc.com/" },
    },
  });
  const tree = await settle();
  expect(client.post).toHaveBeenCalledWith("/sharing", { sharing: true });
  expect(renderToStaticMarkup(tree)).toContain("BBC Home");
  expect(renderToStaticMarkup(tree)).toContain("captures on request");
});

it("does not retry a failed pending capture and reports 404 capture upload as expired", async () => {
  const session = { ...sharingSession(), sharing: false };
  mount(session, false);
  vi.stubGlobal("location", { origin: "https://support.example" });
  extension.request.mockResolvedValue({ ok: true });
  const active = { ...session, sharing: true, generation: 2 };
  client.post.mockImplementation((path: string) =>
    path === "/sharing" ? Promise.resolve(active) : Promise.reject(new ApiError(404)));
  extension.capture.mockResolvedValue({
    image: "aW1n", overview: "b3Y=", contentType: "image/jpeg", pageText: "BBC",
  });
  await settle();
  const listeners = vi.mocked(window.addEventListener).mock.calls
    .filter(([type]) => type === "message")
    .map(([, listener]) => listener as (event: unknown) => void);
  listeners.at(-1)!({
    source: window,
    origin: "https://support.example",
    data: {
      source: "teams-support-extension",
      type: "select-page",
      page: { id: 7, title: "BBC Home", url: "https://www.bbc.com/" },
    },
  });
  await settle();
  client.request.mockResolvedValue({
    ...active,
    pendingCapture: { id: "cap-1", generation: 2, pageTextAllowed: true },
  });
  await vi.advanceTimersByTimeAsync(1000);
  let tree = await settle();
  expect(renderToStaticMarkup(tree)).toContain("This capture request expired. Send /analyse again.");
  expect(renderToStaticMarkup(tree)).not.toContain("No paired support session");
  await vi.advanceTimersByTimeAsync(2000);
  tree = await settle();
  expect(extension.capture).toHaveBeenCalledTimes(1);
});
