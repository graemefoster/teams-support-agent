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
and token checks). To use one, set `MCP_ENDPOINT` on the
specialist to the gateway's MCP URL and pass the gateway's managed identity as
`aiGatewayPrincipalId`. The gateway itself is not in this repo's Bicep.

The orchestrator is a Microsoft Agent Framework **Magentic** workflow: a `SupportManager`
coordinates `SupportAdvisor` (general IT guidance, in-process) and `ScreenSpecialist` (a proxy
that calls the hosted agent over the Responses API). Only the specialist sees screenshots; images
never enter the orchestrator's transcript.

## Nodes

| N# | Node | Runs as | Access control (inbound) | Hosting | Persistence |
| --- | --- | --- | --- | --- | --- |
| N1 | Teams user | Entra user (`tid` + `oid`) | Not applicable (a person) | Teams client | None |
| N2 | Companion SPA (`src/web`) | The signed-in user (Easy Auth session) | Served only to users signed in through the broker's Easy Auth (F9) | Browser, served by the broker | None beyond the Easy Auth session cookie |
| N3 | Capture client (optional). Built: browser extension (`extension/`). Alternatives: the companion's own `getDisplayMedia` screen share (no N3 at all) or a native desktop client. With the extension or screen share the other flows are unchanged. A native client replaces the companion (N2): it signs in with Entra and connects out to the broker directly. See the [capture-method matrix](screenshot-persistence-options.md#capture-method-and-central-admin-policy). | No credential of its own: holds no token or secret and makes no network calls. Uploads go through the companion under the user's Easy Auth session (F10). | Accepts messages only from the paired companion tab and origin, after the user grants host permission; captures only allow-listed HTTPS pages | Extension: Edge/Chrome MV3, loaded unpacked | Extension: `chrome.storage` (trusted companion origin, target tab) |
| N4 | Teams service | Microsoft-operated | Users signed in to the tenant; the app installed for the user | Microsoft 365 | Chat history (M365 retention) |
| N5 | Entra ID | Microsoft-operated | Issues tokens per app registration; the API app registration (`API_CLIENT_ID`) defines the broker's audience | Microsoft Entra | API app registration |
| N6 | Azure Bot | Bot app ID = orchestrator MI (`msaAppType=UserAssignedMSI`) | No traffic to accept. Local auth disabled; configuration changes need Azure RBAC on the resource | Azure Bot Service (F0): registration only (bot ID, messaging endpoint, Teams channel) | None |
| N7 | Orchestrator (`src/agent/dotnet`) | User-assigned MI `teams-support-orchestrator` | `/api/messages`: Bot Framework JWT for the bot app ID, then tenant, user and conversation checks (F2) | App Service `teams-support-orch-*`, .NET 10 | Memory only; session state is in the broker |
| N8 | Broker API + companion host (`src/broker/dotnet`) | User-assigned MI `teams-support-broker` | Easy Auth on every route except `/healthz`. `/api/*`: signed-in users only. `/internal/*`: allow-listed app-only callers (see [Broker authentication](#broker-authentication)) | App Service `teams-support-*`, same plan, VNet-integrated | Table and Blob (N9) |
| N9 | Storage `tssupport*` | Not applicable (data store) | Entra RBAC only: shared keys and anonymous blob access disabled. Only the broker MI holds **Storage Table / Blob Data Contributor**. Public network access disabled; reached over private endpoints | Storage account | Table `SupportSessions`; Blob `support-screenshots` (≤ 5 min) |
| N10 | Screen Specialist (`src/screen-agent/dotnet`) | Foundry agent identity | Foundry Responses API with Entra tokens; callers need **Azure AI User** on the project (the orchestrator MI) | Foundry hosted agent `teams-support-screen-specialist` | Foundry Responses and session state, text only (screenshots stripped) |
| N11 | Chat model. Not tied to a specific model; any model that does the job can be used. This deployment uses `gpt-5.4`. Set per app with `MODEL_DEPLOYMENT`: the orchestrator needs text only, the specialist needs image input. | Not applicable (model deployment) | Entra only (account keys disabled); **Cognitive Services OpenAI User** for the orchestrator MI and the specialist's agent identity | Azure OpenAI deployment in the Foundry account | Not stored (`store=false`) |
| N12 | Application Insights `appi-teams-support-*` | Not applicable (telemetry store) | Entra ingestion only (local auth disabled); **Monitoring Metrics Publisher** for each app identity; readers via Azure RBAC | Azure Monitor | 30 days |
| N13 | Log Analytics `log-teams-support-*` | Not applicable (telemetry store) | Receives this solution's telemetry from N12; readers via Azure RBAC | Workspace behind N12 | 30 days |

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
| F9 | Companion (browser) ↔ Entra: user sign-in, once per browser session | OpenID Connect, App Service Easy Auth (server-directed). The broker redirects the unauthenticated browser to Entra; Entra posts an ID token back through the browser to the broker's `/.auth/login/aad/callback`; Easy Auth validates it and sets an encrypted, `HttpOnly` `AppServiceAuthSession` cookie (8 h default). The token store is off and the SPA's JavaScript never sees a token. | The user's own Entra sign-in, so the tenant's MFA and Conditional Access apply | Only accounts in the customer's tenant: Easy Auth trusts only the issuer `login.microsoftonline.com/{TENANT_ID}/v2.0` and only tokens for the API app registration (`API_CLIENT_ID`). Any user in that tenant can sign in unless *assignment required* is set on the enterprise app (recommended). Signing in grants no data access; each session is limited to its owner by F10. | ID token (to the broker, via the browser), then the session cookie |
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
