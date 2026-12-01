# Architecture

![Teams support architecture](architecture.png)

`N#` marks a node and `F#` a flow; both are keyed to the tables below. Edit the
[draw.io source](architecture.drawio) and re-export the PNG when this changes.

**Networking is simplified.** No VNet or private endpoints are drawn. App Service, Storage and
Foundry can all be reached over private endpoints; in this deployment only the
broker → storage path uses them (see [Not managed by this repo's Bicep](#not-managed-by-this-repos-bicep)). Where every piece of
data is stored, and for how long, is in [Where data is persisted](data-and-telemetry.md).

**AI Gateway recommended.** The diagram shows what this repo deploys: the specialist calls the
broker's MCP endpoint directly (F7). Best practice is to put an AI Gateway (API Management) between
them. It adds a policy layer for non-functional requirements (rate limits, quotas, logging, header
and token checks) and plugs into Microsoft 365 tooling. To use one, set `MCP_ENDPOINT` on the
specialist to the gateway's MCP URL and pass the gateway's managed identity as
`aiGatewayPrincipalId`. The gateway itself is not in this repo's Bicep.

The orchestrator is a Microsoft Agent Framework **Magentic** workflow: a `SupportManager`
coordinates `SupportAdvisor` (general IT guidance, in-process) and `ScreenSpecialist` (a proxy
that calls the hosted agent over the Responses API). Only the specialist sees screenshots; images
never enter the orchestrator's transcript.

## Nodes

| N# | Node | Identity | Hosting | Persistence |
| --- | --- | --- | --- | --- |
| N1 | Teams user | Entra user (`tid` + `oid`) | Teams client | – |
| N2 | Companion SPA (`src/web`) | The signed-in user (Easy Auth session) | Browser, served by the broker | None beyond the Easy Auth session cookie |
| N3 | Capture client (optional). Built: browser extension (`extension/`). Alternatives: the companion's own `getDisplayMedia` screen share (no N3 at all) or a native desktop client. With the extension or screen share the other flows are unchanged. A native client replaces the companion (N2): it signs in with Entra and connects out to the broker directly. See the [capture-method matrix](screenshot-persistence-options.md#capture-method-and-central-admin-policy). | No credential of its own: holds no token or secret and makes no network calls. It acts only for the paired companion origin (host permission the user grants) and accepts messages only from that tab. Uploads go through the companion under the user's Easy Auth session (F10). | Extension: Edge/Chrome MV3, loaded unpacked | Extension: `chrome.storage` (trusted companion origin, target tab) |
| N4 | Teams service | – | Microsoft 365 | Chat history (M365 retention) |
| N5 | Entra ID | – | Microsoft Entra | API app registration (`API_CLIENT_ID`) |
| N6 | Azure Bot | Bot app ID = orchestrator MI (`msaAppType=UserAssignedMSI`) | Azure Bot Service (F0): registration only (bot ID, messaging endpoint, Teams channel); no traffic passes through it | None |
| N7 | Orchestrator (`src/agent/dotnet`) | User-assigned MI `teams-support-orchestrator` | App Service `teams-support-orch-*`, .NET 10 | Memory only; session state is in the broker |
| N8 | Broker API + companion host (`src/broker/dotnet`) | User-assigned MI `teams-support-broker` | App Service `teams-support-*`, same plan, VNet-integrated, Easy Auth | Table and Blob (N9) |
| N9 | Storage `tssupport*` | – | Storage account, public access and shared keys disabled | Table `SupportSessions`; Blob `support-screenshots` (≤ 5 min) |
| N10 | Screen Specialist (`src/screen-agent/dotnet`) | Foundry agent identity | Foundry hosted agent `teams-support-screen-specialist` | Foundry Responses and session state, text only (screenshots stripped) |
| N11 | Chat model. Any deployment that does the job at the lowest price; `gpt-5.4` today. Set per app with `MODEL_DEPLOYMENT`: the orchestrator needs text only, the specialist needs image input. | – | Azure OpenAI deployment in the Foundry account | Not stored (`store=false`) |
| N12 | Application Insights `appi-teams-support-*` | – | Local auth disabled | 30 days |
| N13 | Log Analytics `log-teams-support-*` | – | Workspace behind N12 | 30 days |

## Flows

| F# | From → to | Protocol | AuthN | AuthZ | Data |
| --- | --- | --- | --- | --- | --- |
| F1 | Teams user → Teams | Teams client | User's Teams sign-in | App installed for the user (personal scope) | Chat messages, `/share`, `/analyze` |
| F2 | Teams → orchestrator `/api/messages` (the messaging endpoint registered on N6) | Activity Protocol, HTTPS | Bot Framework JWT | Agents SDK JWT validation (audience = bot app ID = orchestrator MI client ID), then tenant, user and conversation checks | Activities |
| F3 | Orchestrator → Teams (Bot Connector `serviceUrl`) | HTTPS | Orchestrator MI (`UserManagedIdentity`) | Bot Connector accepts tokens for the bot app id | Replies and the `/share` card (plain companion link), subject to the delivery fence |
| F4 | Orchestrator → broker `/internal/*` | HTTPS REST | MI token, scope `{API_CLIENT_ID}/.default`; validated by Easy Auth | App-only token from `TENANT_ID` whose `oid` is `AGENT_PRINCIPAL_ID` (and `azp` is `AGENT_CLIENT_ID`) | Session bind, transcript, commands (claim/complete/fail/delivery), specialist response id |
| F5 | Orchestrator → specialist | Foundry Responses API | MI token, scope `https://ai.azure.com/.default` | **Azure AI User** on the Foundry project | Request text, `previous_response_id`, `support_capture_authorized` metadata |
| F6 | Orchestrator → model | Responses API (`store=false`) | MI token, scope `https://cognitiveservices.azure.com/.default` | **Cognitive Services OpenAI User** | Manager and advisor prompts (text) |
| F7 | Specialist → broker `/internal/mcp` | MCP streamable HTTP | Agent identity token, scope `{API_CLIENT_ID}/.default`; validated by Easy Auth | Caller's `oid` in `ADDITIONAL_SERVICE_PRINCIPAL_IDS` (Bicep parameter `aiGatewayPrincipalId`); the tool runs only if the orchestrator authorized capture for that command | `capture_shared_screen` call; screenshot(s) and page text |
| F8 | Specialist → model | Responses API (`store=false`) | Agent identity, scope `https://cognitiveservices.azure.com/.default` | **Cognitive Services OpenAI User** | Prompt, images, page text |
| F9 | Companion → Entra | OpenID Connect (Easy Auth redirect) | User sign-in | Tenant of the API app registration (v2 issuer) | Easy Auth session |
| F10 | Companion → broker `/api/*` | HTTPS, same origin | Easy Auth session cookie; broker reads `X-MS-CLIENT-PRINCIPAL` | Signed-in user of `TENANT_ID`; owner = `tid` + `oid`; POSTs need `X-Requested-With` | Session status, sharing flag, capture long poll, frame uploads; never the transcript |
| F11 | Capture client ↔ companion | Extension: `window.postMessage` via content-script bridge | Extension accepts only the companion origin the user connected | Only the tab the user chose, on allow-listed hosts | Tab screenshot, overview, page text (Markdown) |
| F12 | Broker → storage | HTTPS (private endpoints in this deployment) | Broker MI | **Storage Table / Blob Data Contributor** | Session rows, frames |
| F13 | Orchestrator, broker → App Insights | Azure Monitor OpenTelemetry | Each app's MI | **Monitoring Metrics Publisher** | Requests, dependencies, logs (no message text or screenshots) |
| F14 | Specialist → App Insights | OpenTelemetry via the Foundry project's App Insights connection | Project MI | **Monitoring Metrics Publisher** | Traces including gen-AI message content |
| F15 | App Insights → Log Analytics | Workspace-based component | – | Azure RBAC for readers | All telemetry |

## How a request flows

1. **`/share`** (F1, F2). The orchestrator binds the Teams user and conversation to a support
   session (`POST /internal/bind`, F4) and replies with a card linking to the companion (F3).
2. **Sign in** (F9). The companion is behind App Service Easy Auth; the user signs in with the
   same Entra account. The broker finds the session by the signed-in `tid` + `oid`, so there is
   nothing to pair.
3. **Start sharing.** The companion captures a screen or window with `getDisplayMedia`, or, with
   the extension (F11), one allowed browser tab plus its page text.
4. **`/analyze`** creates a command. The orchestrator claims it and calls the specialist (F5)
   with `support_capture_authorized=true` and the stored `previous_response_id`.
5. The specialist calls `capture_shared_screen` (F7). The broker records a pending capture;
   the companion, long-polling `GET /api/capture-request` (F10), uploads a fresh frame to
   `/api/frames/{id}` or `/api/pageframes/{id}`. The broker validates it, stores it briefly in
   Blob (F12), returns it in the MCP result and deletes it.
6. The specialist answers using the model (F8). The orchestrator completes the command and replies
   in the original conversation (F3), subject to the delivery fence: stale or stopped commands are
   not delivered.

**Stop sharing** ends capture. **End session** deletes the broker's session row (transcript,
commands, response id). It does not delete Foundry-stored conversation state.

## Broker authentication

- **Easy Auth** (`authsettingsV2`, `webAppAuth` in `infra/main.bicep`) protects every route except
  `/healthz`: `RedirectToLoginPage`, v2 issuer, allowed audiences = API client id, `api://{id}`
  and `API_RESOURCE_URI`, token store off. The broker trusts `X-MS-CLIENT-PRINCIPAL` only when
  `WEBSITE_AUTH_ENABLED=True`.
- **`/api/*`** accepts signed-in users only (no app-only tokens, no service principals). POSTs
  without `X-Requested-With` get `403 xhr_required`. Easy Auth answers an unauthenticated XHR with
  401 or an empty 403; the SPA treats both as "sign in again".
- **`/internal/*`** accepts app-only tokens from `TENANT_ID` whose `oid` is the orchestrator MI
  (`AGENT_PRINCIPAL_ID`) or in `ADDITIONAL_SERVICE_PRINCIPAL_IDS` (the specialist's agent identity, or the AI Gateway MI when a gateway fronts the broker), plus Azure CLI
  tokens of `DEV_SERVICE_USER_IDS`. The transcript is returned only here.
- **Long poll.** `GET /api/capture-request?generation=&sharing=` returns at once when the
  companion's generation or sharing flag is stale or a capture is pending; otherwise it waits up
  to `Companion:CaptureRequestWait` (30 s) and returns 204.
- **Frames** must be PNG or JPEG (signature and header checked with managed StbImageSharp) with
  the longest edge at most 1,920 px.
- **Local mode** (`SUPPORT_LOCAL=1` or Development, no Easy Auth, loopback only): `/api` acts as a
  simulated local user and `/internal` accepts `Bearer $LOCAL_SERVICE_TOKEN`.

All services run as their own identity, not as the end user. The model and the specialist never
see a user token; user identity reaches the broker only through the Easy Auth principal and the
session binding (`tid`/`oid` from the Teams activity).

## Not managed by this repo's Bicep

The VNet, private endpoints, private DNS zones and the broker's VNet integration exist in
`rg-teams-support` but are not declared in `infra/`. The specialist identity's model role is
also granted outside it, as is the optional AI Gateway and its MCP API. Recreate them separately in a new environment.
