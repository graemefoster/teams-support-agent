export interface ExtensionCapture {
  image: string;
  overview?: string;
  contentType: "image/jpeg";
  pageText: string;
}

export interface ExtensionPage {
  id: number;
  title: string;
  url: string;
}

interface ExtensionResult {
  ok: boolean;
  ready?: boolean;
  error?: string;
  image?: string;
  overview?: string;
  contentType?: string;
  pageText?: string;
  pages?: ExtensionPage[];
}

export function extensionRequest(
  type: "list" | "select" | "capture" | "stop",
  options: { includeText?: boolean; tabId?: number; url?: string } = {},
): Promise<ExtensionResult> {
  return new Promise((resolve, reject) => {
    const id = crypto.randomUUID();
    const timer = window.setTimeout(() => {
      window.removeEventListener("message", receive);
      reject(new Error(type === "list"
        ? "Open the browser extension on this companion tab and choose Connect this support companion."
        : "The browser extension did not respond. Refresh this page and try again."));
    }, type === "list" ? 3000 : 25000);
    function receive(event: MessageEvent) {
      if (event.source !== window || event.origin !== location.origin ||
          event.data?.source !== "teams-support-extension" ||
          event.data?.type !== "response" || event.data?.id !== id) return;
      clearTimeout(timer);
      window.removeEventListener("message", receive);
      const result = event.data.result as ExtensionResult;
      if (!result?.ok) reject(new Error(result?.error ?? "Page capture failed."));
      else resolve(result);
    }
    window.addEventListener("message", receive);
    window.postMessage({ source: "teams-support-companion", type, id, ...options }, location.origin);
  });
}

export async function captureExtensionPage(includeText: boolean): Promise<ExtensionCapture> {
  const result = await extensionRequest("capture", { includeText });
  if (typeof result.image !== "string" || result.contentType !== "image/jpeg" ||
      typeof result.pageText !== "string" || result.pageText.length > 20000 ||
      (includeText && typeof result.overview !== "string")) {
    throw new Error("The browser extension returned an invalid capture.");
  }
  return { image: result.image, overview: result.overview, contentType: result.contentType, pageText: result.pageText };
}
