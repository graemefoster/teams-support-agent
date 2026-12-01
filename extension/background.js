import { allowedCompanion, allowedPage, companionPattern } from "./policy.js";

const invalidated = new Set();
// Broker rejects frames whose longest edge exceeds 1920 px; stay under it to absorb rounding.
const MAX_FRAME_EDGE = 1900;
const allowedPopup = (sender) => sender.id === chrome.runtime.id &&
  sender.url === chrome.runtime.getURL("popup.html");

async function state() {
  return chrome.storage.session.get(["companion", "target"]);
}

async function notify(companion, ready) {
  if (!companion) return;
  try { await chrome.tabs.sendMessage(companion.tabId, { type: "status", ready }); }
  catch { await chrome.storage.session.remove(["companion", "target"]); }
}

async function stop() {
  const { companion } = await state();
  await chrome.storage.session.remove("target");
  await notify(companion, false);
}

async function registerBridge(pattern) {
  const scripts = await chrome.scripting.getRegisteredContentScripts({ ids: ["companion"] });
  if (scripts.length && scripts[0].matches?.length === 1 && scripts[0].matches[0] === pattern) return;
  if (scripts.length) await chrome.scripting.unregisterContentScripts({ ids: ["companion"] });
  await chrome.scripting.registerContentScripts([{
    id: "companion", matches: [pattern], js: ["bridge.js"],
    runAt: "document_idle", persistAcrossSessions: true,
  }]);
}

// Reloads and updates do not inject content scripts into open tabs, so restore the bridge.
async function restoreBridge() {
  const { trustedOrigin } = await chrome.storage.local.get("trustedOrigin");
  if (!trustedOrigin) return;
  const pattern = companionPattern(trustedOrigin);
  if (!await chrome.permissions.contains({ origins: [pattern] })) return;
  await registerBridge(pattern);
  for (const tab of await chrome.tabs.query({ url: pattern })) {
    if (!tab.id || !tab.url || new URL(tab.url).origin !== trustedOrigin) continue;
    await chrome.scripting.executeScript({ target: { tabId: tab.id }, files: ["bridge.js"] })
      .catch(() => {});
  }
}

chrome.runtime.onInstalled.addListener(() => { void restoreBridge(); });
chrome.runtime.onStartup.addListener(() => { void restoreBridge(); });

async function fromCompanion(sender, companion) {
  if (!companion || sender.id !== chrome.runtime.id ||
      sender.tab?.id !== companion.tabId || !sender.url) return false;
  const tab = await chrome.tabs.get(companion.tabId);
  return allowedCompanion(sender.url) &&
    new URL(sender.url).origin === companion.origin &&
    !!tab.url && new URL(tab.url).origin === companion.origin;
}

async function trustedSender(sender) {
  const { trustedOrigin } = await chrome.storage.local.get("trustedOrigin");
  if (!sender.tab?.id || sender.frameId !== 0 || !sender.url ||
      !allowedCompanion(sender.url) || new URL(sender.url).origin !== trustedOrigin) return false;
  const tab = await chrome.tabs.get(sender.tab.id);
  return !!tab.url && allowedCompanion(tab.url) && new URL(tab.url).origin === trustedOrigin;
}

// Runs in the page: converts visible DOM to bounded Markdown so raw HTML never leaves the browser.
function readPageText() {
  const limit = 20000;
  const excluded = new Set(["SCRIPT", "STYLE", "NOSCRIPT", "TEMPLATE", "SVG", "CANVAS", "IFRAME",
    "INPUT", "TEXTAREA", "SELECT", "OPTION", "BUTTON"]);
  const blocks = new Set(["P", "DIV", "SECTION", "ARTICLE", "MAIN", "HEADER", "FOOTER", "NAV",
    "ASIDE", "UL", "OL", "TABLE", "THEAD", "TBODY", "BLOCKQUOTE", "FIGURE", "FIGCAPTION", "FORM",
    "DL", "DT", "DD"]);
  let out = "";
  let visited = 0;
  const full = () => out.length >= limit || visited >= 30000;
  const emit = text => { if (!full()) out += text.slice(0, limit - out.length); };
  const newline = (count = 1) => {
    const trimmed = out.replace(/[ \t]+$/, "");
    const existing = trimmed.match(/\n*$/)[0].length;
    out = trimmed + "\n".repeat(Math.max(0, count - existing));
  };
  function visible(element) {
    if (excluded.has(element.tagName.toUpperCase()) || element.isContentEditable || element.hidden ||
        element.getAttribute("aria-hidden") === "true") return false;
    const style = getComputedStyle(element);
    return style.display !== "none" && style.visibility !== "hidden";
  }
  function children(element, listDepth) {
    for (const child of element.childNodes) {
      if (full()) return;
      visit(child, listDepth);
    }
  }
  function visit(node, listDepth) {
    if (full() || visited++ >= 30000) return;
    if (node.nodeType === Node.TEXT_NODE) {
      const text = node.nodeValue?.replace(/\s+/g, " ");
      if (!text) return;
      if (!text.trim()) { if (out && !/\s$/.test(out)) emit(" "); return; }
      emit(/\s$/.test(out) || !out ? text.trimStart() : text);
      return;
    }
    if (node.nodeType !== Node.ELEMENT_NODE || !visible(node)) return;
    const tag = node.tagName.toUpperCase();
    const heading = /^H([1-6])$/.exec(tag);
    if (heading) {
      newline(2);
      emit("#".repeat(Number(heading[1])) + " ");
      children(node, listDepth);
      newline(2);
    } else if (tag === "BR") {
      newline();
    } else if (tag === "HR") {
      newline(2); emit("---"); newline(2);
    } else if (tag === "LI") {
      newline();
      emit("  ".repeat(Math.max(0, listDepth - 1)) + "- ");
      children(node, listDepth);
      newline();
    } else if (tag === "UL" || tag === "OL") {
      newline(listDepth ? 1 : 2);
      children(node, listDepth + 1);
      newline(listDepth ? 1 : 2);
    } else if (tag === "TR") {
      newline();
      emit("| ");
      children(node, listDepth);
      newline();
    } else if (tag === "TD" || tag === "TH") {
      children(node, listDepth);
      emit(" | ");
    } else if (tag === "PRE") {
      newline(2); emit("```\n"); emit((node.textContent ?? "").slice(0, 4000)); newline(); emit("```"); newline(2);
    } else if (tag === "CODE") {
      emit("`"); children(node, listDepth); emit("`");
    } else if (tag === "STRONG" || tag === "B") {
      emit("**"); children(node, listDepth); emit("**");
    } else if (tag === "EM" || tag === "I") {
      emit("_"); children(node, listDepth); emit("_");
    } else if (tag === "A") {
      const href = node.href;
      const safe = /^https?:/i.test(href) ? href.split("#")[0].split("?")[0] : "";
      if (safe) emit("[");
      children(node, listDepth);
      if (safe) emit(`](${safe})`);
    } else if (tag === "IMG") {
      const alt = node.getAttribute("alt")?.trim();
      if (alt) emit(`![${alt.replace(/\s+/g, " ").slice(0, 200)}]`);
    } else if (blocks.has(tag)) {
      newline(tag === "P" || tag === "BLOCKQUOTE" || tag === "TABLE" ? 2 : 1);
      if (tag === "BLOCKQUOTE") emit("> ");
      children(node, listDepth);
      newline(tag === "P" || tag === "BLOCKQUOTE" || tag === "TABLE" ? 2 : 1);
    } else {
      children(node, listDepth);
    }
  }
  if (document.body) visit(document.body, 0);
  return out.replace(/\n{3,}/g, "\n\n").trim().slice(0, limit);
}

// Every capture step is bounded so a hang reports where it stopped instead of a silent timeout.
function step(name, promise, ms = 4000) {
  let timer;
  return Promise.race([
    promise,
    new Promise((_, reject) => { timer = setTimeout(() => reject(new Error(`Capture stuck at ${name} after ${ms}ms.`)), ms); }),
  ]).finally(() => clearTimeout(timer));
}

// Edge "sleeping tabs" and Chrome background throttling freeze hidden tabs, so scripts and
// screenshots never complete. Try in the background first, then briefly show the tab and retry.
async function capture(target, includeText) {
  try {
    return await captureOnce(target, includeText);
  } catch (error) {
    if (!String(error?.message).startsWith("Capture stuck")) throw error;
    console.warn("capture stuck in background; retrying with the page in front", error.message);
  }
  const tab = await chrome.tabs.get(target.tabId);
  const [previous] = await chrome.tabs.query({ active: true, windowId: tab.windowId });
  await chrome.tabs.update(target.tabId, { active: true });
  await chrome.windows.update(tab.windowId, { focused: true }).catch(() => {});
  await new Promise(resolve => setTimeout(resolve, 500));
  try {
    return await captureOnce(target, includeText);
  } finally {
    if (previous?.id && previous.id !== target.tabId) {
      await chrome.tabs.update(previous.id, { active: true }).catch(() => {});
    }
  }
}

async function captureOnce(target, includeText) {
  if (!target || !allowedPage(target.url)) throw new Error("Select an allowed page again.");
  invalidated.delete(target.tabId);
  const tab = await chrome.tabs.get(target.tabId);
  if (tab.url !== target.url || tab.status !== "complete" || !allowedPage(tab.url)) {
    throw new Error("The selected page changed or is still loading.");
  }
  const debuggee = { tabId: target.tabId };
  let attached = false;
  try {
    await step("debugger.attach", chrome.debugger.attach(debuggee, "1.3"));
    attached = true;
    await chrome.debugger.sendCommand(debuggee, "Page.setWebLifecycleState", { state: "active" }).catch(() => {});
    await chrome.debugger.sendCommand(debuggee, "Emulation.setFocusEmulationEnabled", { enabled: true }).catch(() => {});
    const metrics = await step("Page.getLayoutMetrics", chrome.debugger.sendCommand(debuggee, "Page.getLayoutMetrics"));
    const size = metrics.cssContentSize;
    if (!size || !Number.isFinite(size.width) || !Number.isFinite(size.height) ||
        size.width < 1 || size.height < 1 || size.width > 16000 || size.height > 16000) {
      throw new Error("This page is too large for full-page capture.");
    }
    let pageText = "";
    if (includeText) {
      const results = await step("readPageText", chrome.scripting.executeScript({
        target: { tabId: target.tabId },
        func: readPageText,
      }));
      pageText = results[0]?.result;
      if (typeof pageText !== "string") throw new Error("Could not read page text.");
    }
    const viewport = metrics.cssVisualViewport;
    if (!viewport || !Number.isFinite(viewport.pageX) || !Number.isFinite(viewport.pageY) ||
        !Number.isFinite(viewport.clientWidth) || !Number.isFinite(viewport.clientHeight) ||
        viewport.clientWidth < 1 || viewport.clientHeight < 1) {
      throw new Error("Could not determine the visible page area.");
    }
    // With a clip, output pixels = CSS pixels × clip.scale (device pixel ratio is not applied),
    // so scale up to the device pixel ratio for sharp Retina captures, capped at MAX_FRAME_EDGE.
    const ratio = await step("devicePixelRatio", chrome.debugger.sendCommand(debuggee, "Runtime.evaluate", {
      expression: "window.devicePixelRatio", returnByValue: true,
    }));
    const pixelRatio = Number(ratio?.result?.value) > 0 ? Number(ratio.result.value) : 1;
    const fit = (width, height) => Math.min(pixelRatio, MAX_FRAME_EDGE / Math.max(width, height));
    const screenshot = await step("captureScreenshot(visible)", chrome.debugger.sendCommand(debuggee, "Page.captureScreenshot", {
      format: "jpeg", quality: 85, fromSurface: true,
      clip: {
        x: viewport.pageX, y: viewport.pageY,
        width: viewport.clientWidth, height: viewport.clientHeight,
        scale: fit(viewport.clientWidth, viewport.clientHeight),
      },
    }), 6000);
    const overview = includeText ? await step("captureScreenshot(overview)", chrome.debugger.sendCommand(debuggee, "Page.captureScreenshot", {
      format: "jpeg", quality: 75, fromSurface: true, captureBeyondViewport: true,
      clip: {
        x: 0, y: 0, width: size.width, height: size.height,
        scale: fit(size.width, size.height),
      },
    }), 6000) : null;
    const after = await chrome.tabs.get(target.tabId);
    const current = (await state()).target;
    if (invalidated.has(target.tabId) || after.status !== "complete" || after.url !== target.url ||
        current?.tabId !== target.tabId || current.url !== target.url) {
      throw new Error("The page changed while capturing. Select it again.");
    }
    if (!screenshot?.data || (includeText && !overview?.data) ||
        screenshot.data.length + (overview?.data.length ?? 0) > 3_900_000) {
      throw new Error("The page screenshots are too large.");
    }
    return { image: screenshot.data, overview: overview?.data, contentType: "image/jpeg", pageText };
  } finally {
    if (attached) await chrome.debugger.detach(debuggee).catch(() => {});
  }
}

async function listAllowedPages() {
  const tabs = await chrome.tabs.query({});
  return tabs.filter(tab => tab.id && tab.url && allowedPage(tab.url))
    .map(tab => ({ id: tab.id, title: (tab.title || tab.url).slice(0, 256), url: tab.url }));
}

async function handle(message, sender) {
  if (allowedPopup(sender)) {
    if (message.type === "popup-state") {
      const tab = await chrome.tabs.get(message.tabId);
      if (!tab.url || !allowedCompanion(tab.url) ||
          new URL(tab.url).origin !== message.origin) throw new Error("Invalid companion tab.");
      const pattern = companionPattern(tab.url);
      const { trustedOrigin } = await chrome.storage.local.get("trustedOrigin");
      const hasPermission = await chrome.permissions.contains({ origins: [pattern] });
      const connected = trustedOrigin === message.origin && hasPermission;
      if (connected) {
        await registerBridge(pattern);
        await chrome.scripting.executeScript({ target: { tabId: tab.id }, files: ["bridge.js"] });
      }
      return { ok: true, connected };
    }
    if (message.type === "connect") {
      const tab = await chrome.tabs.get(message.tabId);
      if (!tab.url || !allowedCompanion(tab.url) ||
          new URL(tab.url).origin !== message.origin) throw new Error("Invalid companion tab.");
      const pattern = companionPattern(tab.url);
      if (!await chrome.permissions.contains({ origins: [pattern] })) throw new Error("Companion permission is required.");
      const old = await state();
      const { trustedOrigin } = await chrome.storage.local.get("trustedOrigin");
      if (old.companion) await notify(old.companion, false);
      await registerBridge(pattern);
      await chrome.storage.local.set({ trustedOrigin: message.origin });
      const companion = { tabId: tab.id, origin: message.origin };
      await chrome.storage.session.set({ companion });
      await chrome.storage.session.remove("target");
      await chrome.scripting.executeScript({ target: { tabId: tab.id }, files: ["bridge.js"] });
      await notify(companion, false);
      if (trustedOrigin && companionPattern(trustedOrigin) !== pattern) {
        await chrome.permissions.remove({ origins: [companionPattern(trustedOrigin)] });
      }
      return { ok: true };
    }
    throw new Error("Unknown extension action.");
  }
  const { companion, target } = await state();
  if (message.type === "list") {
    if (!await trustedSender(sender)) throw new Error("Companion not connected.");
    if (companion?.tabId !== sender.tab.id) {
      if (companion) await notify(companion, false);
      await chrome.storage.session.remove("target");
      await chrome.storage.session.set({ companion: {
        tabId: sender.tab.id, origin: new URL(sender.url).origin,
      } });
    }
    return { ok: true, pages: await listAllowedPages() };
  }
  if (!await fromCompanion(sender, companion)) throw new Error("Companion not connected.");
  if (message.type === "select") {
    const tab = await chrome.tabs.get(message.tabId);
    if (tab.id === companion.tabId || !tab.url || tab.url !== message.url ||
        !allowedPage(tab.url) || tab.status !== "complete") {
      throw new Error("This page is not allowed or is still loading.");
    }
    await chrome.storage.session.set({ target: { tabId: tab.id, url: tab.url } });
    await notify(companion, true);
    return { ok: true };
  }
  if (message.type === "stop") { await stop(); return { ok: true }; }
  if (message.type === "capture" && typeof message.includeText === "boolean") {
    return { ok: true, ...await capture(target, message.includeText) };
  }
  throw new Error("Unknown companion request.");
}

chrome.runtime.onMessage.addListener((message, sender, reply) => {
  handle(message, sender).then(reply, error =>
    reply({ ok: false, error: error instanceof Error ? error.message : "Page capture failed." }));
  return true;
});

chrome.tabs.onUpdated.addListener((tabId, change) => {
  if (change.status !== "loading" && !change.url) return;
  invalidated.add(tabId);
  void state().then(async ({ companion, target }) => {
    if (companion?.tabId === tabId) {
      await chrome.storage.session.remove(["companion", "target"]);
    } else if (target?.tabId === tabId) {
      await stop();
    }
  });
});
chrome.tabs.onRemoved.addListener((tabId) => {
  invalidated.add(tabId);
  void state().then(async ({ companion, target }) => {
    if (companion?.tabId === tabId) await chrome.storage.session.remove(["companion", "target"]);
    else if (target?.tabId === tabId) await stop();
  });
});
