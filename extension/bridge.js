(() => {
  // A reload leaves an orphaned copy behind; the newest injection always replaces it.
  globalThis.__teamsSupportBridge?.();
  const send = (payload) => window.postMessage({ source: "teams-support-extension", ...payload }, location.origin);
  const onStatus = (message) => {
    if (message?.type === "status") send({ type: "status", ready: message.ready });
  };
  chrome.runtime.onMessage.addListener(onStatus);
  globalThis.__teamsSupportBridge = () => {
    window.removeEventListener("message", relay);
    try { chrome.runtime.onMessage.removeListener(onStatus); } catch { /* context already gone */ }
  };
  function relay(event) {
    if (event.source !== window || event.origin !== location.origin ||
        event.data?.source !== "teams-support-companion") return;
    const { type, id, includeText, tabId, url } = event.data;
    if (!["list", "select", "capture", "stop"].includes(type)) return;
    // An orphaned copy (extension reloaded) must stay silent so a fresh copy can answer.
    const detach = () => window.removeEventListener("message", relay);
    if (!chrome.runtime?.id) return detach();
    try {
      chrome.runtime.sendMessage({ type, includeText, tabId, url }).then(
        result => send({ type: "response", id, result }),
        error => /context invalidated/i.test(error.message) ? detach()
          : send({ type: "response", id, result: { ok: false, error: error.message } }),
      );
    } catch {
      detach();
    }
  }
  window.addEventListener("message", relay);
  send({ type: "connected" });
})();
