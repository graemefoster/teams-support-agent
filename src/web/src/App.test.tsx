import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { afterEach, expect, it, vi } from "vitest";
import { App } from "./App";
import { ApiError } from "./api";
import type { SupportSession } from "./api";

const teams = vi.hoisted(() => ({ embedded: false, initialized: true }));
const client = vi.hoisted(() => ({ post: vi.fn(), request: vi.fn(), redeem: vi.fn() }));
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
  initializeAuth: vi.fn(async () => ({ signedIn: true, companion: !teams.embedded })),
}));

vi.mock("./teams", () => ({
  get isEmbedded() { return teams.embedded; },
  initializeTeams: vi.fn(async () => teams.embedded && teams.initialized),
  getTeamsAuthToken: vi.fn(),
  openCompanion: vi.fn(),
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

  expect(client.redeem).toHaveBeenCalledExactlyOnceWith("session.synthetic-code");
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
it("keeps capture controls and a read-only transcript, with no browser command UI", () => {
  vi.stubGlobal("window", { location: { href: "https://support.example/" } });
  const html = renderToStaticMarkup(createElement(App));
  expect(html).toContain("Start sharing");
  expect(html).toContain("Stop sharing");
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
  expect(html).not.toContain("Start sharing");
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
