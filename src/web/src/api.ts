/** Easy Auth sign-in page; returns the user to the companion root after login. */
export const SIGN_IN_URL = "/.auth/login/aad?post_login_redirect_uri=/";

/** A screen capture the broker is waiting for, fenced to one sharing generation. */
export interface PendingCapture {
  id: string;
  generation: number;
  pageTextAllowed: boolean;
}

/** The signed-in user's support session as reported by the broker. */
export interface SupportSession {
  id: string;
  status: string;
  sharing: boolean;
  generation: number;
  busy: boolean;
  pendingCapture?: PendingCapture;
}

/** The Easy Auth session cookie is missing or expired, so the user must sign in again. */
export class SignInRequired extends Error {
  constructor() {
    super("Your sign-in has expired. Sign in again to continue.");
    this.name = "SignInRequired";
  }
}

/** A broker response that is neither successful nor an authentication failure. */
export class ApiError extends Error {
  constructor(public readonly status: number, detail?: string) {
    super(describeStatus(status, detail));
    this.name = "ApiError";
  }
}

/** Maps a broker status to a user-facing message without echoing unexpected response bodies. */
function describeStatus(status: number, detail?: string): string {
  if ((status === 400 || status === 413) && detail) return detail;
  switch (status) {
    case 403: return "Your account cannot access this support session.";
    case 404: return "No support session yet. Send /share to the support bot in Teams, then refresh this page.";
    case 409: return "The session changed or another command is running. Try again.";
    case 410: return "This request expired. Ask for a fresh screen capture.";
    case 429: return "Too many requests. Please wait a moment.";
    default: return "The support service could not complete the request. Please try again.";
  }
}

/** The broker's own explanation for a rejected request, when it sent one. */
async function brokerMessage(response: Response): Promise<string | undefined> {
  try {
    const body = await response.json() as { message?: unknown };
    return typeof body.message === "string" ? body.message.slice(0, 300) : undefined;
  } catch { return undefined; }
}

/** Parses a successful response body, treating 204 and empty bodies as no content. */
async function readBody<T>(response: Response): Promise<T | undefined> {
  if (response.status === 204) return undefined;
  const body = await response.text();
  if (!body) return undefined;
  try { return JSON.parse(body) as T; }
  catch { throw new Error("The support service returned an unreadable response. Please try again."); }
}

/**
 * Detects an Easy Auth rejection of an unauthenticated XHR request: App Service answers 401,
 * or 403 with an empty body, whereas broker authorization failures always carry a JSON body.
 */
function isSignInRejection(response: Response): boolean {
  return response.status === 401 ||
    (response.status === 403 && response.headers.get("content-length") === "0");
}

/**
 * Calls the same-origin broker API with the Easy Auth session cookie.
 * Resolves to `undefined` for 204 responses and throws {@link SignInRequired} when Easy Auth
 * rejects the request as unauthenticated.
 */
export async function apiRequest<T>(path: string, init: RequestInit = {}): Promise<T | undefined> {
  init.signal?.throwIfAborted();
  const headers = new Headers(init.headers);
  headers.set("X-Requested-With", "XMLHttpRequest");
  const response = await fetch(`/api${path}`, { ...init, headers, cache: "no-store", credentials: "same-origin" });
  if (isSignInRejection(response)) throw new SignInRequired();
  if (!response.ok) throw new ApiError(response.status, await brokerMessage(response));
  return readBody<T>(response);
}

/** Posts a JSON body to the broker API. */
export function apiPost<T>(path: string, body?: unknown, signal?: AbortSignal): Promise<T | undefined> {
  return apiRequest<T>(path, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
    signal,
  });
}

/** Posts a JSON body to the broker API and requires the updated session in the response. */
export async function postForSession(path: string, body?: unknown): Promise<SupportSession> {
  const session = await apiPost<SupportSession>(path, body);
  if (!session) throw new Error("The support service returned an unreadable response. Please try again.");
  return session;
}

/** Best-effort report of a browser-side step so it appears in the broker logs. */
export function reportDiagnostic(event: string, detail = ""): void {
  void apiPost("/diagnostics", { event, detail: detail.slice(0, 1000) }).catch(() => undefined);
}

/** A readable message for any failure, hiding internals of unexpected errors. */
export function describeError(error: unknown): string {
  return error instanceof Error ? error.message : "Something went wrong. Please try again.";
}

/** Whether a failure is only the cancellation of work this page abandoned. */
export function isAbort(error: unknown): boolean {
  return error instanceof DOMException && error.name === "AbortError";
}
