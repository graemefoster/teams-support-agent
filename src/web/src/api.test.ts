import { afterEach, describe, expect, it, vi } from "vitest";
import { apiPost, apiRequest, ApiError, SignInRequired } from "./api";

afterEach(() => vi.unstubAllGlobals());

/** Stubs fetch with one response and returns the mock for inspection. */
function respond(response: Response) {
  const fetch = vi.fn().mockResolvedValue(response);
  vi.stubGlobal("fetch", fetch);
  return fetch;
}

describe("apiRequest", () => {
  it("sends the Easy Auth cookie and the anti-forgery header, never a bearer token", async () => {
    const fetch = respond(new Response(JSON.stringify({ id: "session" }), { status: 200 }));
    await expect(apiRequest("/session")).resolves.toEqual({ id: "session" });
    const [url, init] = fetch.mock.calls[0];
    expect(url).toBe("/api/session");
    expect(init.credentials).toBe("same-origin");
    expect(init.cache).toBe("no-store");
    expect(init.headers.get("X-Requested-With")).toBe("XMLHttpRequest");
    expect(init.headers.has("Authorization")).toBe(false);
  });

  it("resolves 204 long-poll timeouts to undefined", async () => {
    respond(new Response(null, { status: 204 }));
    await expect(apiRequest("/capture-request")).resolves.toBeUndefined();
  });

  it("preserves binary content type, generation, and cancellation", async () => {
    const fetch = respond(new Response(null, { status: 204 }));
    const frame = new Blob(["test"], { type: "image/jpeg" });
    const controller = new AbortController();
    await apiRequest("/frames/request-1", {
      method: "POST", body: frame, signal: controller.signal,
      headers: { "Content-Type": "image/jpeg", "X-Capture-Generation": "4" },
    });
    const [, init] = fetch.mock.calls[0];
    expect(init.body).toBe(frame);
    expect(init.signal).toBe(controller.signal);
    expect(init.headers.get("Content-Type")).toBe("image/jpeg");
    expect(init.headers.get("X-Capture-Generation")).toBe("4");
    expect(init.headers.get("X-Requested-With")).toBe("XMLHttpRequest");
  });

  it("never sends a request that was already canceled", async () => {
    const fetch = respond(new Response(null, { status: 204 }));
    const controller = new AbortController();
    controller.abort();
    await expect(apiRequest("/frames/request-1", { signal: controller.signal })).rejects.toMatchObject({ name: "AbortError" });
    expect(fetch).not.toHaveBeenCalled();
  });

  it("reports 401 as an expired sign-in", async () => {
    respond(new Response(null, { status: 401 }));
    await expect(apiRequest("/session")).rejects.toBeInstanceOf(SignInRequired);
  });

  it("reports Easy Auth's empty 403 as an expired sign-in but keeps broker 403s as errors", async () => {
    respond(new Response(null, { status: 403, headers: { "content-length": "0" } }));
    await expect(apiRequest("/session")).rejects.toBeInstanceOf(SignInRequired);
    respond(new Response(JSON.stringify({ code: "forbidden", message: "No." }), { status: 403 }));
    await expect(apiRequest("/session")).rejects.toBeInstanceOf(ApiError);
  });

  it("explains 404 as a missing support session", async () => {
    respond(new Response(null, { status: 404 }));
    await expect(apiRequest("/session")).rejects.toThrow(
      "No support session yet. Send /share to the support bot in Teams, then refresh this page.");
  });

  it("does not display response bodies that may contain sensitive data", async () => {
    respond(new Response("sensitive diagnostics", { status: 500 }));
    await expect(apiRequest("/session")).rejects.toEqual(new ApiError(500));
  });

  it("shows the broker's validation message for rejected requests", async () => {
    respond(new Response(JSON.stringify({ error: "invalid_request", message: "Frame too large." }), { status: 400 }));
    await expect(apiRequest("/pageframes/x")).rejects.toThrow("Frame too large.");
  });
});

describe("apiPost", () => {
  it("serializes JSON with its content type and the anti-forgery header", async () => {
    const fetch = respond(new Response(JSON.stringify({ sharing: true }), { status: 200 }));
    await apiPost("/sharing", { sharing: true });
    const [url, init] = fetch.mock.calls[0];
    expect(url).toBe("/api/sharing");
    expect(init.method).toBe("POST");
    expect(init.headers.get("Content-Type")).toBe("application/json");
    expect(init.headers.get("X-Requested-With")).toBe("XMLHttpRequest");
    expect(JSON.parse(init.body)).toEqual({ sharing: true });
  });
});
