import { allowedCompanion, allowedPage, companionPattern } from "./policy.js";

/** Tabs that navigated or closed since a capture started; a capture of such a tab is discarded. */
const invalidated = new Set();

/** The broker rejects frames whose longest edge exceeds 1920 px; stay under it to absorb rounding. */
const MAX_FRAME_EDGE = 1900;

/** Largest CSS page dimension accepted for a full-page overview capture. */
const MAX_PAGE_EDGE = 16000;

/** Combined base64 length budget for the visible and overview screenshots. */
const MAX_SCREENSHOT_DATA = 3_900_000;

/** Default time budget for a single capture step. */
const STEP_TIMEOUT_MS = 4000;

/** Time budget for a single screenshot. */
const SCREENSHOT_TIMEOUT_MS = 6000;

/** Delay that lets a tab woken from background throttling render before retrying. */
const WAKE_DELAY_MS = 500;

/** Whether a message comes from this extension's own popup. */
const allowedPopup = (sender) => sender.id === chrome.runtime.id &&
  sender.url === chrome.runtime.getURL("popup.html");

/** Reads the paired companion tab and the selected target page from session storage. */
async function state() {
  return chrome.storage.session.get(["companion", "target"]);
}

/** Tells the companion page whether a target is selected; forgets the pairing if it is gone. */
async function notify(companion, ready) {
  if (!companion) return;
  try { await chrome.tabs.sendMessage(companion.tabId, { type: "status", ready }); }
  catch { await chrome.storage.session.remove(["companion", "target"]); }
}

/** Clears the selected target page and tells the companion it is no longer ready. */
async function stop() {
  const { companion } = await state();
  await chrome.storage.session.remove("target");
  await notify(companion, false);
}

/** Registers the bridge content script for the companion origin, replacing any other pattern. */
async function registerBridge(pattern) {
  const scripts = await chrome.scripting.getRegisteredContentScripts({ ids: ["companion"] });
  if (scripts.length && scripts[0].matches?.length === 1 && scripts[0].matches[0] === pattern) return;
  if (scripts.length) await chrome.scripting.unregisterContentScripts({ ids: ["companion"] });
  await chrome.scripting.registerContentScripts([{
    id: "companion", matches: [pattern], js: ["bridge.js"],
    runAt: "document_idle", persistAcrossSessions: true,
  }]);
}

/** Injects the bridge into a tab immediately rather than waiting for its next page load. */
async function injectBridge(tabId) {
  await chrome.scripting.executeScript({ target: { tabId }, files: ["bridge.js"] });
}

/** Re-injects the bridge into every open tab that belongs to the trusted companion origin. */
async function injectBridgeIntoOpenTabs(pattern, trustedOrigin) {
  for (const tab of await chrome.tabs.query({ url: pattern })) {
    if (!tab.id || !tab.url || new URL(tab.url).origin !== trustedOrigin) continue;
    await injectBridge(tab.id).catch(() => {});
  }
}

/**
 * Reloads and updates do not inject content scripts into open tabs, so restore the bridge for
 * the trusted companion origin when the extension starts.
 */
async function restoreBridge() {
  const { trustedOrigin } = await chrome.storage.local.get("trustedOrigin");
  if (!trustedOrigin) return;
  const pattern = companionPattern(trustedOrigin);
  if (!await chrome.permissions.contains({ origins: [pattern] })) return;
  await registerBridge(pattern);
  await injectBridgeIntoOpenTabs(pattern, trustedOrigin);
}

chrome.runtime.onInstalled.addListener(() => { void restoreBridge(); });
chrome.runtime.onStartup.addListener(() => { void restoreBridge(); });

/** Whether a message comes from the currently paired companion tab on its paired origin. */
async function fromCompanion(sender, companion) {
  if (!companion || sender.id !== chrome.runtime.id ||
      sender.tab?.id !== companion.tabId || !sender.url) return false;
  const tab = await chrome.tabs.get(companion.tabId);
  return allowedCompanion(sender.url) &&
    new URL(sender.url).origin === companion.origin &&
    !!tab.url && new URL(tab.url).origin === companion.origin;
}

/** Whether a message comes from the top frame of a tab on the trusted companion origin. */
async function trustedSender(sender) {
  const { trustedOrigin } = await chrome.storage.local.get("trustedOrigin");
  if (!sender.tab?.id || sender.frameId !== 0 || !sender.url ||
      !allowedCompanion(sender.url) || new URL(sender.url).origin !== trustedOrigin) return false;
  const tab = await chrome.tabs.get(sender.tab.id);
  return !!tab.url && allowedCompanion(tab.url) && new URL(tab.url).origin === trustedOrigin;
}

/**
 * Runs inside the selected page and converts its visible DOM to bounded Markdown so raw HTML
 * never leaves the browser. It is injected through `chrome.scripting.executeScript`, so every
 * helper it uses must be declared inside it.
 */
function readPageText() {
  const LIMIT = 20000;
  const MAX_NODES = 30000;
  const MAX_PRE_LENGTH = 4000;
  const MAX_ALT_LENGTH = 200;
  const EXCLUDED_TAGS = new Set(["SCRIPT", "STYLE", "NOSCRIPT", "TEMPLATE", "SVG", "CANVAS",
    "IFRAME", "INPUT", "TEXTAREA", "SELECT", "OPTION", "BUTTON"]);
  const BLOCK_TAGS = new Set(["P", "DIV", "SECTION", "ARTICLE", "MAIN", "HEADER", "FOOTER", "NAV",
    "ASIDE", "UL", "OL", "TABLE", "THEAD", "TBODY", "BLOCKQUOTE", "FIGURE", "FIGCAPTION", "FORM",
    "DL", "DT", "DD"]);
  const SPACED_BLOCK_TAGS = new Set(["P", "BLOCKQUOTE", "TABLE"]);
  let out = "";
  let visited = 0;

  /** Whether the output length or node budget is exhausted. */
  const full = () => out.length >= LIMIT || visited >= MAX_NODES;

  /** Appends text, truncated to the remaining output budget. */
  const emit = text => { if (!full()) out += text.slice(0, LIMIT - out.length); };

  /** Trims trailing spaces and ensures the output ends with at least `count` line breaks. */
  const newline = (count = 1) => {
    const trimmed = out.replace(/[ \t]+$/, "");
    const existing = trimmed.match(/\n*$/)[0].length;
    out = trimmed + "\n".repeat(Math.max(0, count - existing));
  };

  /** Whether an element is rendered and is not a script, embed or form control. */
  function visible(element) {
    if (EXCLUDED_TAGS.has(element.tagName.toUpperCase()) || element.isContentEditable ||
        element.hidden || element.getAttribute("aria-hidden") === "true") return false;
    const style = getComputedStyle(element);
    return style.display !== "none" && style.visibility !== "hidden";
  }

  /** Visits an element's child nodes until the budget runs out. */
  function children(element, listDepth) {
    for (const child of element.childNodes) {
      if (full()) return;
      visit(child, listDepth);
    }
  }

  /** Emits an element's children surrounded by inline Markdown markers. */
  function inline(node, listDepth, marker) {
    emit(marker);
    children(node, listDepth);
    emit(marker);
  }

  /** Emits a text node with collapsed whitespace and no doubled spaces. */
  function visitText(node) {
    const text = node.nodeValue?.replace(/\s+/g, " ");
    if (!text) return;
    if (!text.trim()) {
      if (out && !/\s$/.test(out)) emit(" ");
      return;
    }
    emit(/\s$/.test(out) || !out ? text.trimStart() : text);
  }

  /** Emits an H1–H6 element as a Markdown heading of the same level. */
  function visitHeading(node, level, listDepth) {
    newline(2);
    emit("#".repeat(level) + " ");
    children(node, listDepth);
    newline(2);
  }

  /** Emits a list item as a bullet indented by its list nesting depth. */
  function visitListItem(node, listDepth) {
    newline();
    emit("  ".repeat(Math.max(0, listDepth - 1)) + "- ");
    children(node, listDepth);
    newline();
  }

  /** Emits a list, separating top-level lists from surrounding text with a blank line. */
  function visitList(node, listDepth) {
    newline(listDepth ? 1 : 2);
    children(node, listDepth + 1);
    newline(listDepth ? 1 : 2);
  }

  /** Emits a table row as a Markdown table row. */
  function visitTableRow(node, listDepth) {
    newline();
    emit("| ");
    children(node, listDepth);
    newline();
  }

  /** Emits a table cell followed by a column separator. */
  function visitTableCell(node, listDepth) {
    children(node, listDepth);
    emit(" | ");
  }

  /** Emits preformatted text as a bounded fenced code block. */
  function visitPre(node) {
    newline(2);
    emit("```\n");
    emit((node.textContent ?? "").slice(0, MAX_PRE_LENGTH));
    newline();
    emit("```");
    newline(2);
  }

  /** Emits a link, keeping only HTTP(S) targets stripped of query string and fragment. */
  function visitLink(node, listDepth) {
    const href = node.href;
    const safe = /^https?:/i.test(href) ? href.split("#")[0].split("?")[0] : "";
    if (safe) emit("[");
    children(node, listDepth);
    if (safe) emit(`](${safe})`);
  }

  /** Emits an image's bounded alt text; images without alt text are skipped. */
  function visitImage(node) {
    const alt = node.getAttribute("alt")?.trim();
    if (alt) emit(`![${alt.replace(/\s+/g, " ").slice(0, MAX_ALT_LENGTH)}]`);
  }

  /** Emits a block element on its own lines, quoting blockquotes. */
  function visitBlock(node, tag, listDepth) {
    const breaks = SPACED_BLOCK_TAGS.has(tag) ? 2 : 1;
    newline(breaks);
    if (tag === "BLOCKQUOTE") emit("> ");
    children(node, listDepth);
    newline(breaks);
  }

  const renderers = new Map([
    ["BR", () => newline()],
    ["HR", () => { newline(2); emit("---"); newline(2); }],
    ["LI", visitListItem],
    ["UL", visitList],
    ["OL", visitList],
    ["TR", visitTableRow],
    ["TD", visitTableCell],
    ["TH", visitTableCell],
    ["PRE", visitPre],
    ["CODE", (node, listDepth) => inline(node, listDepth, "`")],
    ["STRONG", (node, listDepth) => inline(node, listDepth, "**")],
    ["B", (node, listDepth) => inline(node, listDepth, "**")],
    ["EM", (node, listDepth) => inline(node, listDepth, "_")],
    ["I", (node, listDepth) => inline(node, listDepth, "_")],
    ["A", visitLink],
    ["IMG", visitImage],
  ]);

  /** Emits a visible element using the Markdown rendering for its tag. */
  function visitElement(node, listDepth) {
    const tag = node.tagName.toUpperCase();
    const heading = /^H([1-6])$/.exec(tag);
    if (heading) visitHeading(node, Number(heading[1]), listDepth);
    else if (renderers.has(tag)) renderers.get(tag)(node, listDepth);
    else if (BLOCK_TAGS.has(tag)) visitBlock(node, tag, listDepth);
    else children(node, listDepth);
  }

  /** Visits one DOM node, counting it against the node budget. */
  function visit(node, listDepth) {
    if (full() || visited++ >= MAX_NODES) return;
    if (node.nodeType === Node.TEXT_NODE) visitText(node);
    else if (node.nodeType === Node.ELEMENT_NODE && visible(node)) visitElement(node, listDepth);
  }

  if (document.body) visit(document.body, 0);
  return out.replace(/\n{3,}/g, "\n\n").trim().slice(0, LIMIT);
}

/**
 * Bounds a capture step so a hang reports where it stopped instead of failing with a silent
 * timeout.
 */
function step(name, promise, ms = STEP_TIMEOUT_MS) {
  let timer;
  return Promise.race([
    promise,
    new Promise((_, reject) => {
      timer = setTimeout(() => reject(new Error(`Capture stuck at ${name} after ${ms}ms.`)), ms);
    }),
  ]).finally(() => clearTimeout(timer));
}

/** Whether an error came from a capture step that timed out. */
function isCaptureStuck(error) {
  return String(error?.message).startsWith("Capture stuck");
}

/**
 * Activates and focuses the target tab so a frozen background tab renders again.
 * Returns the tab that was previously active in that window.
 */
async function bringTabToFront(tabId) {
  const tab = await chrome.tabs.get(tabId);
  const [previous] = await chrome.tabs.query({ active: true, windowId: tab.windowId });
  await chrome.tabs.update(tabId, { active: true });
  await chrome.windows.update(tab.windowId, { focused: true }).catch(() => {});
  await new Promise(resolve => setTimeout(resolve, WAKE_DELAY_MS));
  return previous;
}

/** Re-activates the tab that was active before the target was brought to the front. */
async function restoreActiveTab(previous, targetTabId) {
  if (previous?.id && previous.id !== targetTabId) {
    await chrome.tabs.update(previous.id, { active: true }).catch(() => {});
  }
}

/**
 * Captures the target page. Edge "sleeping tabs" and Chrome background throttling freeze hidden
 * tabs so scripts and screenshots never complete; capture is tried in the background first, then
 * retried once with the tab briefly brought to the front.
 */
async function capture(target, includeText) {
  try {
    return await captureOnce(target, includeText);
  } catch (error) {
    if (!isCaptureStuck(error)) throw error;
    console.warn("capture stuck in background; retrying with the page in front", error.message);
  }
  const previous = await bringTabToFront(target.tabId);
  try {
    return await captureOnce(target, includeText);
  } finally {
    await restoreActiveTab(previous, target.tabId);
  }
}

/** Fails unless the target is an allowed page that is fully loaded at its selected URL. */
async function assertTargetReady(target) {
  if (!target || !allowedPage(target.url)) throw new Error("Select an allowed page again.");
  invalidated.delete(target.tabId);
  const tab = await chrome.tabs.get(target.tabId);
  if (tab.url !== target.url || tab.status !== "complete" || !allowedPage(tab.url)) {
    throw new Error("The selected page changed or is still loading.");
  }
}

/** Runs `action` with the debugger attached to a tab, always detaching afterwards. */
async function withDebugger(tabId, action) {
  const debuggee = { tabId };
  let attached = false;
  try {
    await step("debugger.attach", chrome.debugger.attach(debuggee, "1.3"));
    attached = true;
    return await action(debuggee);
  } finally {
    if (attached) await chrome.debugger.detach(debuggee).catch(() => {});
  }
}

/** Best-effort request that a throttled page behave as active and focused while capturing. */
async function wakePage(debuggee) {
  await chrome.debugger.sendCommand(debuggee, "Page.setWebLifecycleState", { state: "active" })
    .catch(() => {});
  await chrome.debugger.sendCommand(debuggee, "Emulation.setFocusEmulationEnabled", { enabled: true })
    .catch(() => {});
}

/** Returns the full page size in CSS pixels, rejecting pages too large to capture. */
function pageContentSize(metrics) {
  const size = metrics.cssContentSize;
  if (!size || !Number.isFinite(size.width) || !Number.isFinite(size.height) ||
      size.width < 1 || size.height < 1 || size.width > MAX_PAGE_EDGE || size.height > MAX_PAGE_EDGE) {
    throw new Error("This page is too large for full-page capture.");
  }
  return size;
}

/** Returns the visible viewport in CSS pixels, rejecting missing or empty viewports. */
function visibleViewport(metrics) {
  const viewport = metrics.cssVisualViewport;
  if (!viewport || !Number.isFinite(viewport.pageX) || !Number.isFinite(viewport.pageY) ||
      !Number.isFinite(viewport.clientWidth) || !Number.isFinite(viewport.clientHeight) ||
      viewport.clientWidth < 1 || viewport.clientHeight < 1) {
    throw new Error("Could not determine the visible page area.");
  }
  return viewport;
}

/** Extracts the page's visible text as Markdown when requested; otherwise returns "". */
async function readTargetText(tabId, includeText) {
  if (!includeText) return "";
  const results = await step("readPageText", chrome.scripting.executeScript({
    target: { tabId },
    func: readPageText,
  }));
  const pageText = results[0]?.result;
  if (typeof pageText !== "string") throw new Error("Could not read page text.");
  return pageText;
}

/** Reads the page's device pixel ratio, falling back to 1 when it is unavailable. */
async function devicePixelRatio(debuggee) {
  const ratio = await step("devicePixelRatio", chrome.debugger.sendCommand(debuggee, "Runtime.evaluate", {
    expression: "window.devicePixelRatio", returnByValue: true,
  }));
  return Number(ratio?.result?.value) > 0 ? Number(ratio.result.value) : 1;
}

/**
 * Returns a clip scale for a region. With a clip, output pixels are CSS pixels × scale (the device
 * pixel ratio is not applied), so scale up to the device pixel ratio for sharp high-DPI captures,
 * capped so the longest edge stays within MAX_FRAME_EDGE.
 */
function clipScale(pixelRatio, width, height) {
  return Math.min(pixelRatio, MAX_FRAME_EDGE / Math.max(width, height));
}

/** Captures a JPEG of a clipped page region within the screenshot time budget. */
function screenshot(debuggee, name, options) {
  return step(`captureScreenshot(${name})`, chrome.debugger.sendCommand(debuggee,
    "Page.captureScreenshot", { format: "jpeg", fromSurface: true, ...options }), SCREENSHOT_TIMEOUT_MS);
}

/** Captures the part of the page currently visible in the viewport. */
async function captureVisible(debuggee, viewport, pixelRatio) {
  return fitWithinFrameEdge(await screenshot(debuggee, "visible", {
    quality: 85,
    clip: {
      x: viewport.pageX, y: viewport.pageY,
      width: viewport.clientWidth, height: viewport.clientHeight,
      scale: clipScale(pixelRatio, viewport.clientWidth, viewport.clientHeight),
    },
  }), 85);
}

/** Captures the whole page, including content beyond the viewport. */
async function captureOverview(debuggee, size, pixelRatio) {
  return fitWithinFrameEdge(await screenshot(debuggee, "overview", {
    quality: 75, captureBeyondViewport: true,
    clip: {
      x: 0, y: 0, width: size.width, height: size.height,
      scale: clipScale(pixelRatio, size.width, size.height),
    },
  }), 75);
}

/** Decodes a base64 string into bytes. */
function base64ToBytes(data) {
  return Uint8Array.from(atob(data), c => c.charCodeAt(0));
}

/** Encodes bytes as a base64 string without exceeding the argument limit of String.fromCharCode. */
function bytesToBase64(bytes) {
  let binary = "";
  for (let i = 0; i < bytes.length; i += 0x8000) {
    binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  }
  return btoa(binary);
}

/**
 * Guarantees a JPEG screenshot's longest edge is within MAX_FRAME_EDGE. Chrome does not always
 * honour the clip scale (for example on high-DPI displays or with captureBeyondViewport), so the
 * decoded size is checked and the image is redrawn smaller when needed.
 */
async function fitWithinFrameEdge(capture, quality) {
  const bitmap = await createImageBitmap(new Blob([base64ToBytes(capture.data)], { type: "image/jpeg" }));
  try {
    const longest = Math.max(bitmap.width, bitmap.height);
    if (longest <= MAX_FRAME_EDGE) return capture;
    const scale = MAX_FRAME_EDGE / longest;
    const canvas = new OffscreenCanvas(
      Math.max(1, Math.floor(bitmap.width * scale)), Math.max(1, Math.floor(bitmap.height * scale)));
    canvas.getContext("2d").drawImage(bitmap, 0, 0, canvas.width, canvas.height);
    const blob = await canvas.convertToBlob({ type: "image/jpeg", quality: quality / 100 });
    return { ...capture, data: bytesToBase64(new Uint8Array(await blob.arrayBuffer())) };
  } finally {
    bitmap.close();
  }
}

/** Fails if the target navigated, reloaded or was deselected while it was being captured. */
async function assertTargetUnchanged(target) {
  const after = await chrome.tabs.get(target.tabId);
  const current = (await state()).target;
  if (invalidated.has(target.tabId) || after.status !== "complete" || after.url !== target.url ||
      current?.tabId !== target.tabId || current.url !== target.url) {
    throw new Error("The page changed while capturing. Select it again.");
  }
}

/** Fails if a required screenshot is missing or the screenshots exceed the payload budget. */
function assertScreenshotsUsable(visible, overview, includeText) {
  if (!visible?.data || (includeText && !overview?.data) ||
      visible.data.length + (overview?.data.length ?? 0) > MAX_SCREENSHOT_DATA) {
    throw new Error("The page screenshots are too large.");
  }
}

/**
 * Makes one capture attempt: the visible viewport and, when text is requested, the page text
 * and a full-page overview.
 */
async function captureOnce(target, includeText) {
  await assertTargetReady(target);
  return withDebugger(target.tabId, async debuggee => {
    await wakePage(debuggee);
    const metrics = await step("Page.getLayoutMetrics", chrome.debugger.sendCommand(debuggee, "Page.getLayoutMetrics"));
    const size = pageContentSize(metrics);
    const pageText = await readTargetText(target.tabId, includeText);
    const viewport = visibleViewport(metrics);
    const pixelRatio = await devicePixelRatio(debuggee);
    const visible = await captureVisible(debuggee, viewport, pixelRatio);
    const overview = includeText ? await captureOverview(debuggee, size, pixelRatio) : null;
    await assertTargetUnchanged(target);
    assertScreenshotsUsable(visible, overview, includeText);
    return { image: visible.data, overview: overview?.data, contentType: "image/jpeg", pageText };
  });
}

/** Lists open tabs on allowed pages that the companion may offer for selection. */
async function listAllowedPages() {
  const tabs = await chrome.tabs.query({});
  return tabs.filter(tab => tab.id && tab.url && allowedPage(tab.url))
    .map(tab => ({ id: tab.id, title: (tab.title || tab.url).slice(0, 256), url: tab.url }));
}

/** Loads the tab named by a popup message and checks it is an allowed companion on that origin. */
async function popupCompanionTab(message) {
  const tab = await chrome.tabs.get(message.tabId);
  if (!tab.url || !allowedCompanion(tab.url) ||
      new URL(tab.url).origin !== message.origin) throw new Error("Invalid companion tab.");
  return tab;
}

/** Reports whether the popup's tab is the connected companion, re-injecting the bridge if so. */
async function handlePopupState(message) {
  const tab = await popupCompanionTab(message);
  const pattern = companionPattern(tab.url);
  const { trustedOrigin } = await chrome.storage.local.get("trustedOrigin");
  const hasPermission = await chrome.permissions.contains({ origins: [pattern] });
  const connected = trustedOrigin === message.origin && hasPermission;
  if (connected) {
    await registerBridge(pattern);
    await injectBridge(tab.id);
  }
  return { ok: true, connected };
}

/** Drops the host permission of a previously trusted origin that the new pairing replaces. */
async function revokeReplacedOrigin(previousOrigin, pattern) {
  if (previousOrigin && companionPattern(previousOrigin) !== pattern) {
    await chrome.permissions.remove({ origins: [companionPattern(previousOrigin)] });
  }
}

/** Pairs the popup's tab as the companion, trusting its origin in place of any earlier one. */
async function handleConnect(message) {
  const tab = await popupCompanionTab(message);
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
  await injectBridge(tab.id);
  await notify(companion, false);
  await revokeReplacedOrigin(trustedOrigin, pattern);
  return { ok: true };
}

/** Handles a request from the extension popup. */
async function handlePopupMessage(message) {
  if (message.type === "popup-state") return handlePopupState(message);
  if (message.type === "connect") return handleConnect(message);
  throw new Error("Unknown extension action.");
}

/** Makes the sending trusted tab the companion, unpairing any other companion tab. */
async function adoptCompanionTab(sender, companion) {
  if (companion?.tabId === sender.tab.id) return;
  if (companion) await notify(companion, false);
  await chrome.storage.session.remove("target");
  await chrome.storage.session.set({ companion: {
    tabId: sender.tab.id, origin: new URL(sender.url).origin,
  } });
}

/** Lists selectable pages for a trusted companion tab, pairing it as the companion. */
async function handleList(sender, companion) {
  if (!await trustedSender(sender)) throw new Error("Companion not connected.");
  await adoptCompanionTab(sender, companion);
  return { ok: true, pages: await listAllowedPages() };
}

/** Selects a loaded, allowed page (other than the companion itself) as the capture target. */
async function handleSelect(message, companion) {
  const tab = await chrome.tabs.get(message.tabId);
  if (tab.id === companion.tabId || !tab.url || tab.url !== message.url ||
      !allowedPage(tab.url) || tab.status !== "complete") {
    throw new Error("This page is not allowed or is still loading.");
  }
  await chrome.storage.session.set({ target: { tabId: tab.id, url: tab.url } });
  await notify(companion, true);
  return { ok: true };
}

/** Handles a request relayed by the bridge from the companion page. */
async function handleCompanionMessage(message, sender) {
  const { companion, target } = await state();
  if (message.type === "list") return handleList(sender, companion);
  if (!await fromCompanion(sender, companion)) throw new Error("Companion not connected.");
  if (message.type === "select") return handleSelect(message, companion);
  if (message.type === "stop") { await stop(); return { ok: true }; }
  if (message.type === "capture" && typeof message.includeText === "boolean") {
    return { ok: true, ...await capture(target, message.includeText) };
  }
  throw new Error("Unknown companion request.");
}

/** Routes a runtime message to the popup or companion handler according to its sender. */
async function handle(message, sender) {
  if (allowedPopup(sender)) return handlePopupMessage(message);
  return handleCompanionMessage(message, sender);
}

chrome.runtime.onMessage.addListener((message, sender, reply) => {
  handle(message, sender).then(reply, error =>
    reply({ ok: false, error: error instanceof Error ? error.message : "Page capture failed." }));
  return true;
});

/**
 * Invalidates in-flight captures of a tab that navigated or closed, and unpairs the companion or
 * deselects the target if that tab was one of them.
 */
function forgetTab(tabId) {
  invalidated.add(tabId);
  void state().then(async ({ companion, target }) => {
    if (companion?.tabId === tabId) await chrome.storage.session.remove(["companion", "target"]);
    else if (target?.tabId === tabId) await stop();
  });
}

chrome.tabs.onUpdated.addListener((tabId, change) => {
  if (change.status !== "loading" && !change.url) return;
  forgetTab(tabId);
});
chrome.tabs.onRemoved.addListener(forgetTab);
