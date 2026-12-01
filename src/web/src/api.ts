import type { AuthClient } from "./auth";
import { SignInRequired } from "./auth";

export interface SessionEvent {
  id: string;
  role: "user" | "assistant" | "system";
  text: string;
  source: "teams" | "companion" | "agent";
  createdAt: string;
}

export interface SupportSession {
  id: string;
  status: string;
  sharing: boolean;
  generation: number;
  events: SessionEvent[];
  pendingCapture?: { id: string; generation: number; pageTextAllowed?: boolean };
  busy: boolean;
}

export class ApiError extends Error {
  constructor(public readonly status: number, detail?: string) {
    super((status === 400 || status === 413) && detail ? detail
      : status === 404 ? "No paired support session. Open a fresh link from the Teams bot."
      : status === 409 ? "The session changed or another command is running. Try again."
      : status === 410 ? "This request expired. Ask for a fresh screen capture."
      : status === 403 ? "Your account cannot access this support session."
      : status === 429 ? "Too many requests. Please wait a moment."
      : "The support service could not complete the request. Please try again.");
  }
}

/** The broker's own explanation for a rejected request, when it sent one. */
async function errorMessage(response: Response): Promise<string | undefined> {
  try {
    const body = await response.json() as { message?: unknown };
    return typeof body.message === "string" ? body.message.slice(0, 300) : undefined;
  } catch { return undefined; }
}

export class Api {
  constructor(private readonly auth: AuthClient) {}

  async request<T>(path: string, init: RequestInit = {}): Promise<T> {
    const token = await this.auth.token();
    init.signal?.throwIfAborted();
    const headers = new Headers(init.headers);
    if (token) headers.set("Authorization", `Bearer ${token}`);
    const response = await fetch(`/api${path}`, {
      ...init,
      headers,
      cache: "no-store",
      credentials: "same-origin",
    });
    if (response.status === 401) throw new SignInRequired();
    if (!response.ok) throw new ApiError(response.status, await errorMessage(response));
    if (response.status === 204) return undefined as T;
    const body = await response.text();
    if (!body) return undefined as T;
    try { return JSON.parse(body) as T; }
    catch { throw new Error("The support service returned an unreadable response. Please try again."); }
  }

  /** Best-effort report of a browser-side step so it appears in the broker logs. */
  diagnostic(event: string, detail = ""): void {
    void this.post("/diagnostics", { event, detail: detail.slice(0, 1000) }).catch(() => undefined);
  }

  post<T>(path: string, body?: unknown, signal?: AbortSignal): Promise<T> {
    return this.request(path, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: body === undefined ? undefined : JSON.stringify(body),
      signal,
    });
  }
}

export async function redeemCompanion(pairingCode: string, token: string, signal?: AbortSignal): Promise<SupportSession> {
  const response = await fetch("/api/handoff/redeem", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      Authorization: `Bearer ${token}`,
    },
    body: JSON.stringify({ pairingCode }),
    cache: "no-store",
    credentials: "same-origin",
    signal,
  });
  if (!response.ok) throw new ApiError(response.status);
  return response.json() as Promise<SupportSession>;
}
