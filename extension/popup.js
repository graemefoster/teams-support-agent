import { allowedCompanion, companionPattern } from "./policy.js";

const status = document.getElementById("status");
const intro = document.getElementById("intro");
const originLabel = document.getElementById("origin");
const connect = document.getElementById("connect");
let tab;

/** Shows that the current companion tab is already connected. */
function showConnected() {
  intro.textContent = "Connected. Choose a BBC tab inside the support companion.";
  originLabel.textContent = "";
  connect.hidden = true;
  status.textContent = "";
}

/** Offers to connect the current companion tab's origin. */
function showNotConnected(origin) {
  intro.textContent = "Connect this support companion once, then choose a BBC tab inside the companion.";
  originLabel.textContent = `Companion: ${origin}`;
  connect.hidden = false;
  connect.disabled = false;
}

/** Asks the background worker whether the current tab is connected and updates the popup. */
async function refreshState() {
  if (!tab) return;
  const origin = new URL(tab.url).origin;
  const result = await chrome.runtime.sendMessage({ type: "popup-state", tabId: tab.id, origin });
  if (!result?.ok) {
    status.textContent = result?.error ?? "Could not check extension status.";
    return;
  }
  if (result.connected) showConnected();
  else showNotConnected(origin);
}

/** Requests host permission for the current tab's origin and pairs it as the companion. */
async function connectCompanion() {
  const origin = new URL(tab.url).origin;
  const granted = await chrome.permissions.request({ origins: [companionPattern(tab.url)] });
  if (!granted) throw new Error("Permission was not granted.");
  const result = await chrome.runtime.sendMessage({ type: "connect", tabId: tab.id, origin });
  if (!result?.ok) throw new Error(result?.error ?? "Could not connect the companion.");
  await refreshState();
}

chrome.tabs.query({ active: true, currentWindow: true }).then(([active]) => {
  if (!active?.id || !active.url || !allowedCompanion(active.url)) {
    intro.textContent = "Switch to your support companion tab, then open this extension menu.";
    return;
  }
  tab = active;
  void refreshState();
});

connect.addEventListener("click", () => {
  if (!tab) return;
  connectCompanion().catch(error => {
    status.textContent = error instanceof Error ? error.message : "Connection failed.";
  });
});
