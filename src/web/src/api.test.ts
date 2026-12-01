import { afterEach, describe, expect, it, vi } from "vitest";
import { Api, ApiError } from "./api";
import { SignInRequired } from "./auth";
import type { AuthClient } from "./auth";

const auth = (): AuthClient => ({
  signedIn: true,
  redirectError: false,
  companion: false,
  signIn: vi.fn(),
  token: vi.fn().mockResolvedValue("test-token"),
  redeemToken: vi.fn().mockResolvedValue("test-token"),
});

afterEach(() => vi.unstubAllGlobals());

describe("Api", () => {
  it("uses bearer headers, not query parameters", async () => {
    const fetch = vi.fn().mockResolvedValue(new Response(JSON.stringify({ id: "session" }), { status: 200 }));
    vi.stubGlobal("fetch", fetch);
    await expect(new Api(auth()).request("/session")).resolves.toEqual({ id: "session" });
    const [url, init] = fetch.mock.calls[0];
    expect(url).toBe("/api/session");
    expect(init.headers.get("Authorization")).toBe("Bearer test-token");
    expect(init.cache).toBe("no-store");
    expect(init.credentials).toBe("same-origin");
  });

  it("uses the HttpOnly companion cookie without an Authorization header", async () => {
    const client = auth();
    client.companion = true;
    client.token = vi.fn().mockResolvedValue(null);
    const fetch = vi.fn().mockResolvedValue(new Response(JSON.stringify({ id: "session" }), { status: 200 }));
    vi.stubGlobal("fetch", fetch);
    await new Api(client).request("/session");
    const [, init] = fetch.mock.calls[0];
    expect(init.headers.has("Authorization")).toBe(false);
    expect(init.credentials).toBe("same-origin");
  });

  it("preserves binary content type, generation, and cancellation", async () => {
    const fetch = vi.fn().mockResolvedValue(new Response(null, { status: 204 }));
    vi.stubGlobal("fetch", fetch);
    const frame = new Blob(["test"], { type: "image/jpeg" });
    const controller = new AbortController();
    await new Api(auth()).request("/frames/request-1", {
      method: "POST", body: frame, signal: controller.signal,
      headers: { "Content-Type": "image/jpeg", "X-Capture-Generation": "4" },
    });
    const [, init] = fetch.mock.calls[0];
    expect(init.body).toBe(frame);
    expect(init.signal).toBe(controller.signal);
    expect(init.headers.get("Content-Type")).toBe("image/jpeg");
    expect(init.headers.get("X-Capture-Generation")).toBe("4");
  });

  it("never sends an upload canceled while waiting for its token", async () => {
    const client = auth();
    let release: (token: string) => void = () => undefined;
    client.token = () => new Promise((resolve) => { release = resolve; });
    const fetch = vi.fn();
    vi.stubGlobal("fetch", fetch);
    const controller = new AbortController();
    const pending = new Api(client).request("/frames/request-1", { signal: controller.signal });
    controller.abort();
    release("late-token");
    await expect(pending).rejects.toMatchObject({ name: "AbortError" });
    expect(fetch).not.toHaveBeenCalled();
  });

  it("requests explicit sign-in for 401 without opening an interactive flow", async () => {
    const client = auth();
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response(null, { status: 401 })));
    await expect(new Api(client).request("/session")).rejects.toBeInstanceOf(SignInRequired);
    expect(client.signIn).not.toHaveBeenCalled();
  });

  it("does not display response bodies that may contain sensitive data", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response("sensitive diagnostics", { status: 500 })));
    await expect(new Api(auth()).request("/session")).rejects.toEqual(new ApiError(500));
  });

  it("shows the broker's validation message for rejected requests", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response(
      JSON.stringify({ error: "invalid_request", message: "Frame too large." }), { status: 400 })));
    await expect(new Api(auth()).request("/pageframes/x")).rejects.toThrow("Frame too large.");
  });

  it("serializes sharing controls with the requested content type", async () => {
    const fetch = vi.fn().mockResolvedValue(new Response(JSON.stringify({ sharing: true }), { status: 200 }));
    vi.stubGlobal("fetch", fetch);
    await new Api(auth()).post("/sharing", { sharing: true });
    const [, init] = fetch.mock.calls[0];
    expect(init.headers.get("Content-Type")).toBe("application/json");
    expect(JSON.parse(init.body)).toEqual({ sharing: true });
  });
});
