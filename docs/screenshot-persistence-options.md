# Screenshot persistence and control options

This matrix records an architecture discussion, not a verified inventory of the
deployed Azure resources. Foundry storage implementation details, retention
defaults, and available controls need validation against the deployed setup.

## Persistence by layer

| Layer | What may be stored | Lifetime discussed | Controls / options |
|---|---|---|---|
| Browser companion | Shared-tab video and captured screenshot in browser memory. | While sharing/capturing. | Tab-only capture; explicit consent; stop tracks and invalidate pending captures on Stop sharing. No screenshot archive in browser storage. |
| Broker session storage - Azure Tables | Conversation text, session metadata and command state, not screenshot bytes. | Until session cleanup. | Tenant/user isolation; delete app-owned history on session end; retention sweep; redact sensitive text before storing it. |
| Screenshot relay - Azure Blob Storage | Raw screenshot bytes handed from the companion to the screen specialist. | Intended to be seconds, with expiry cleanup. | Dedicated ephemeral account; delete-on-consume; short broker retention; lifecycle backstop; disable soft delete, versioning and backups where the retention requirement demands it. Managed-identity access; network restrictions and encryption controls as required. |
| Foundry Responses gateway | Text requests, responses and response/conversation identifiers. Screenshot bytes are fetched separately inside the specialist, rather than included in the orchestrator's gateway request. | Platform/configuration dependent. | Verify actual stored payloads; use supported response/conversation deletion and retention controls. Assess customer-owned storage, private networking and encryption where supported by the selected Foundry setup. |
| Screen-specialist agent session/history | **Implemented Option B (2026-12-01):** screenshots and page text are removed by `InMemoryChatHistoryProvider`'s `StorageInputRequestMessageFilter` before the session is saved; only text (requests, answers, a removal placeholder) persists. Verified live on 2026-12-01: capture turn 8,056 input tokens, follow-up 1,218 (images no longer re-sent). Before that change: raw screenshot content. Confirmed indirectly on 2026-12-01: `InMemoryChatHistoryProvider` history is saved to Foundry's `agent-framework/sessions` state store after each turn, and a follow-up turn with no new capture sent 7,517 input tokens versus 7,340 for the capture turn, so the earlier images are re-sent on every follow-up. Local filesystem storage is also possible when configured. | Until the Foundry session state is deleted; ending the support session does not delete it. | Option A: retain visual history with short retention, access isolation and explicit cleanup. Option B: strip image content before persistence and retain only redacted text observations. |
| Azure OpenAI model inference | Screenshot and prompt submitted for vision inference. Provider monitoring is separate from application response storage. | Application response storage is disabled through `store=false`; monitoring retention depends on the resource's applicable policy. | Verify `store=false`; assess eligibility for modified abuse monitoring; select appropriate deployment geography and network controls. `store=false` alone does not establish zero retention. |
| Teams chat | Agent guidance and observations as text, not screenshot attachments in this design. | Organization's Microsoft 365 retention policies. | Redact sensitive details before delivery; apply Teams retention policies. Deleting broker history does not delete Teams messages. |

## Main design options

| Option | Visual follow-ups | Persisted screenshot content | Trade-off |
|---|---|---|---|
| A - Retain multimodal session history | Can revisit details from the previous screenshot without recapturing. | May exist in the agent session store beyond the Blob relay. | Richer follow-ups, but requires explicit retention, deletion and storage governance. |
| B - Persist redacted text observations only **(current)** | Answers from the saved observation; needs a fresh capture for details not recorded. | Removed from persisted agent history; temporary relay and inference handling still exist. | Less retained sensitive data, but reduced visual recall. |
| B variant - Keep images in container RAM only | Available while that process/session remains alive. | No deliberate image persistence in agent history. | Loses visual context on restart or scale-out unless another capture is requested. |

Deleting the relay Blob does not prove the screenshot is gone everywhere.
Agent-session serialization and model-provider retention must be assessed
separately.

## Capture method comparison

Each option is a column. "Built" columns describe this repo's code; the others
describe what the platform API allows.

| | Screen share in the companion (`getDisplayMedia`, tab only) | Extension with `chrome.debugger` | Extension with `tabs.captureVisibleTab` | Native client application |
|---|---|---|---|---|
| Built in this repo | Yes | Yes (current) | No | No |
| Screenshot of what the user can see (viewport) | Yes | Yes | Yes | Yes |
| Screenshot of the full page beyond the viewport | No | Yes, a downscaled full-page overview | No | No |
| Page text | No | Yes, up to 20,000 characters | Possible with an extra scripting permission | No; would need accessibility APIs or OCR |
| Page URL | No | Yes | Yes | No; window title only |
| Captures a tab the user isn't looking at | Yes, the shared tab keeps streaming | Yes; if the browser has frozen the tab, it is briefly brought to the front | No, only the active tab of the focused window | Any window that isn't minimised |
| Other applications or the desktop | No (restricted to browser tabs by design) | No | No | Yes |
| Image size | Up to 1,024 px longest edge | Up to 1,900 px longest edge, at device resolution | Device resolution of the visible area | Native resolution |
| Restricted to approved sites | No; any tab the user picks | Yes, allow-listed HTTPS sites | Possible | Possible, by window or app |
| What the user does | Picks the tab once when sharing starts | Pairs the extension and picks the page once | Same as the `chrome.debugger` extension | Grants OS screen-recording permission once, then picks a window |
| Install required | None | Extension | Extension | Desktop app deployed by IT |
| What the user sees while capturing | Browser's sharing indicator | "Started debugging this browser" banner on each capture | Nothing | OS screen-recording indicator |
| Companion page must stay open | Yes | Yes, it relays uploads | Yes | No, with the outbound-only design |
| Listens for requests from other sites | No | No | No | Only if built as a localhost listener |
| Likelihood of being blocked by central policy | Low to medium | High | Medium | Low once IT deploys it |

Admin policy and request-handling details for each method follow below.

## Capture method and central admin policy

Each capture method can be blocked by browser or device policy that the
customer's IT administrators control centrally. Policy names below are from the
Microsoft Edge and Apple deployment documentation; the effect on this
extension has not been tested against a managed device.

| Capture method | What it provides | Central admin can block it with | Likelihood in a managed estate |
|---|---|---|---|
| Companion page `getDisplayMedia()` (user picks a tab or screen) | Pixels of the chosen surface only: no URL, page text or full-page overview. User must pick the surface each time. | Edge [`ScreenCaptureAllowed`](https://learn.microsoft.com/deployedge/microsoft-edge-policies/screencaptureallowed) = false makes screen-share APIs fail. An origin can be exempted with `ScreenCaptureAllowedByOrigins` / `TabCaptureAllowedByOrigins`. macOS MDM can deny the browser Screen Recording ([PPPC payload](https://support.apple.com/guide/deployment/privacy-preferences-policy-control-payload-dep38df53c2a/web)). | Low to medium. An origin exemption is a small, routine request. |
| Browser extension using `chrome.debugger` (current) | Visible area at device resolution, page text, full-page overview, background tabs. | [`DeveloperToolsAvailability`](https://learn.microsoft.com/deployedge/microsoft-edge-policies/developertoolsavailability) = 2 explicitly covers "CDP connections through the chrome.debugger extension API". [`ExtensionSettings`](https://learn.microsoft.com/deployedge/microsoft-edge-policies/extensionsettings) `blocked_permissions: ["debugger"]`, `ExtensionInstallBlocklist` or allowlist-only installs. Users also see a "started debugging this browser" banner. | **High.** Disabled developer tools and extension allowlists are common baselines, and security teams object to the `debugger` permission. |
| Browser extension using `tabs.captureVisibleTab` | Visible area of the active tab in a focused window only. | Extension install policy (as above). | Medium. Rejected: no background-tab or full-page capture. |
| Native client application (Windows Graphics Capture / macOS ScreenCaptureKit) | Any window or screen the user selects, independent of the browser and its policies. | App control: Intune, AppLocker or WDAC on Windows. macOS MDM can deny Screen Recording but cannot silently grant it; the user approves once. | Not a blocker once IT deploys it, because deployment is the approval. Without IT deployment it cannot run. |

Conclusion: anything beyond user-picked pixels depends on the `debugger`
extension, which is likely to be blocked by central policy. A properly deployed
client application is the reliable path for a production rollout.

### How each method receives a capture request

A capture request must only ever come from the companion. The methods differ
in whether any other website on the user's machine could reach them.

| Capture method | Listens for requests? | What stops a malicious website triggering a capture |
|---|---|---|
| Companion `getDisplayMedia()` | No. It runs inside the companion page. | The browser's own share picker: only the page that asked receives the stream, and only after the user picks a surface. |
| Browser extension (current) | No. It has no `externally_connectable` entry, so web pages cannot message it directly. | Its bridge script is injected only into the companion origin the user paired from the extension popup and granted host permission for. Every request is rechecked against the paired tab, top frame and origin. Targets are limited to allow-listed HTTPS pages. |
| Native client application | Usually yes: a local HTTP or WebSocket port on `127.0.0.1` so the companion can call it. | Nothing by default. Any website the user opens can call `http://127.0.0.1:<port>`, so this is the classic local-listener attack. |

A native client therefore needs one of these designs, not a bare localhost
listener. With the first design the companion app is not needed at all: the
client's own sign-in binds it to the user's sessions.

- **Outbound only (preferred). No companion app is needed.** The client opens
  no port and signs in as the user with Entra. It keeps one outbound connection
  to the broker (long-poll, SignalR or Web PubSub) and receives only the share
  requests whose session matches its token's tenant and user. When the user
  asks to share in Teams, the client shows its own consent prompt and window
  picker, which replaces the companion's Share button. Screenshots go straight up
  to the broker. The client calls the broker API and holds no storage
  permissions. If the user is signed in on several devices, either the first
  client to accept takes the session or the Teams card asks which device to
  use.
- **Browser native messaging.** The extension launches the client over stdio,
  and the browser lets only the extension IDs in the client's host manifest
  connect. No port is opened, but the extension is still required.
- **A localhost listener, only if unavoidable.** Reject requests whose `Origin`
  is not the companion, and require a per-session pairing secret that the user
  confirms in the client. Browser
  [Private Network Access](https://developer.chrome.com/blog/private-network-access-preflight)
  preflights help but are not enough on their own.
