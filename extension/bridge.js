/**
 * Content script injected into the companion page. It relays the companion's requests to the
 * background worker and posts replies and readiness updates back to the page, only ever on the
 * page's own origin.
 */
(() => {
  const RELAYED_TYPES = ["list", "select", "capture", "stop"];

  /** Posts a message to the companion page, restricted to the page's own origin. */
  function send(payload) {
    window.postMessage({ source: "teams-support-extension", ...payload }, location.origin);
  }

  /** Forwards readiness updates from the background worker to the companion page. */
  function onStatus(message) {
    if (message?.type === "status") send({ type: "status", ready: message.ready });
  }

  /** Stops relaying companion requests from this copy of the bridge. */
  function detach() {
    window.removeEventListener("message", relay);
  }

  /** Removes this copy's listeners; removing the runtime listener fails once the context is gone. */
  function teardown() {
    detach();
    try { chrome.runtime.onMessage.removeListener(onStatus); } catch { }
  }

  /** Whether a window message is a relayable request posted by the companion page itself. */
  function isCompanionRequest(event) {
    return event.source === window && event.origin === location.origin &&
      event.data?.source === "teams-support-companion" && RELAYED_TYPES.includes(event.data.type);
  }

  /** Reports a failed request, or goes silent if the extension context was invalidated. */
  function onRequestFailed(id, error) {
    if (/context invalidated/i.test(error.message)) detach();
    else send({ type: "response", id, result: { ok: false, error: error.message } });
  }

  /**
   * Relays a companion request to the background worker. An orphaned copy (left behind when the
   * extension reloads) stays silent so a freshly injected copy can answer instead.
   */
  function relay(event) {
    if (!isCompanionRequest(event)) return;
    const { type, id, includeText, tabId, url } = event.data;
    if (!chrome.runtime?.id) return detach();
    try {
      chrome.runtime.sendMessage({ type, includeText, tabId, url }).then(
        result => send({ type: "response", id, result }),
        error => onRequestFailed(id, error),
      );
    } catch {
      detach();
    }
  }

  /** Starts relaying, first tearing down any orphaned copy left behind by an extension reload. */
  function start() {
    globalThis.__teamsSupportBridge?.();
    chrome.runtime.onMessage.addListener(onStatus);
    globalThis.__teamsSupportBridge = teardown;
    window.addEventListener("message", relay);
    send({ type: "connected" });
  }

  start();
})();
