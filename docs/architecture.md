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

Each row answers: what the flow is for, how the caller proves who it is (AuthN), what decides it is
allowed (AuthZ), and what data crosses it. All network flows use HTTPS (TLS 1.2+).

| F# | From → to | Purpose | AuthN | AuthZ | Data |
| --- | --- | --- | --- | --- | --- |
| F1 | Teams user → Teams | The user chats with the support app, including `/share` and `/analyze` | The user's normal Teams sign-in | Teams lets the user message the app only if it is installed for them (personal chat) | Chat messages |
| F2 | Teams → orchestrator `/api/messages` | Teams delivers each chat message to the orchestrator, at the messaging endpoint registered on Azure Bot (N6) | Teams sends a signed Bot Framework token; the orchestrator checks the signature, issuer, expiry and audience (the bot's app ID) | The orchestrator accepts only Teams messages from the customer's tenant (`TENANT_ID`) with an Entra user ID, in a personal chat. Follow-ups such as `/analyze` must match the user and chat that started the session | The user's message and Teams conversation details |
| F3 | Orchestrator → Teams | The orchestrator posts replies and the `/share` card back into the user's chat | The orchestrator's managed identity gets a Bot Framework token | Teams accepts it because the managed identity *is* the bot's app ID. The orchestrator replies only to a command that is still current, so a stopped or superseded request is never delivered | Reply text; the `/share` card containing the companion link |
| F4 | Orchestrator → broker `/internal/*` | The orchestrator stores and reads session state: binds a Teams chat to a session, records the chat history, claims and completes commands | The orchestrator's managed identity gets a token for the broker's app registration; Easy Auth validates it | The broker accepts only app tokens from the customer's tenant whose identity is the orchestrator's managed identity (`AGENT_PRINCIPAL_ID`), or another identity explicitly listed in configuration | Session ID, Teams user and chat reference, chat history, command status, specialist conversation ID |
| F5 | Orchestrator → specialist | The orchestrator asks the specialist to look at the user's screen and answer | The orchestrator's managed identity gets a Foundry token | Azure RBAC: the orchestrator's identity has **Azure AI User** on the Foundry project | The user's request text, session and command IDs, and a capture flag. Fixed code (not the AI) sets the flag only when the user explicitly asked: `/analyze`, the card's **Analyze** button, or a message starting "analyze my screen", "look at my screen" or "inspect my screen". It allows one capture for that turn; the broker enforces the same rule independently (F7) |
| F6 | Orchestrator → model | The orchestrator's planner and IT advisor generate text answers | The orchestrator's managed identity gets an Azure OpenAI token (account keys are disabled) | Azure RBAC: **Cognitive Services OpenAI User** | Prompts and answers, text only. Not stored by the service (`store=false`) |
| F7 | Specialist → broker `/internal/mcp` | The specialist asks for a screenshot of what the user is sharing (MCP tool `capture_shared_screen`) | The specialist's Foundry agent identity gets a token for the broker's app registration; Easy Auth validates it | The broker accepts only app tokens from the customer's tenant whose identity is listed in configuration. A capture succeeds only when **all** hold: the command exists in that session and is running, the user explicitly asked with `/analyze`, the user is sharing right now, and no other capture is pending | Request: session and command IDs. Response: the screenshot, an optional full-page overview and the page text |
| F8 | Specialist → model | The specialist reads the screenshot and page text and writes the answer | The specialist's agent identity gets an Azure OpenAI token (account keys are disabled) | Azure RBAC: **Cognitive Services OpenAI User** | Prompt, screenshot, page text and answer. Not stored by the service (`store=false`) |
| F9 | Companion (browser) ↔ Entra | The user signs in to the companion page, once per browser session | The user's own Entra sign-in, so the tenant's MFA and Conditional Access apply. The broker's sign-in layer (Easy Auth) redirects the browser to Entra; Entra sends an ID token back through the browser to the broker, which validates it and sets an encrypted, `HttpOnly` session cookie (8 h default). The page's JavaScript never sees a token, and tokens are not stored | Only accounts in the customer's tenant, for this app's registration. Any user in that tenant can sign in unless *Assignment required* is set on the Entra enterprise app (recommended). Signing in gives access to nothing by itself; F10 limits each user to their own session | ID token (to the broker, via the browser), then the session cookie |
| F10 | Companion → broker `/api/*` | The companion page shows session status, turns sharing on and off, waits for capture requests and uploads screenshots | The session cookie from F9; Easy Auth passes the validated user to the broker | Users only (app tokens are refused), from the customer's tenant. Every request is limited to sessions owned by that user (tenant ID + user ID). Requests from other websites are refused, and state changes require a header that other sites cannot send without the broker's permission | Session status, sharing on/off, capture requests, screenshot uploads. Never the chat history |
| F11 | Capture client ↔ companion | The extension passes screenshots of the chosen browser tab to the companion page. Inside the user's browser, not over the network | No credentials. The extension only talks to the companion website the user paired it with | Only the tab the user picked, and only on allowed HTTPS sites | Screenshot, optional full-page overview, page text |
| F12 | Broker → storage | The broker saves session state and holds screenshots briefly until the specialist collects them | The broker's managed identity (shared keys are disabled) | Azure RBAC: **Storage Table Data Contributor** and **Storage Blob Data Contributor**, for the broker only. Reached over private endpoints | Table: one row per session (owner, Teams chat reference, chat history, commands, sharing state). Blob: screenshots and page text, deleted once handed to the specialist and in any case within 5 minutes |
| F13 | Orchestrator, broker → App Insights | Operational telemetry | Each app's managed identity (local auth is disabled) | Azure RBAC: **Monitoring Metrics Publisher** | Requests, dependencies, errors, timings and IDs. No message text or screenshots |
| F14 | Specialist → App Insights | Operational telemetry, including AI traces | The Foundry project's managed identity, through the project's App Insights connection | Azure RBAC: **Monitoring Metrics Publisher** | Traces that include the prompts, page text and answers (see [Where data is persisted](data-and-telemetry.md)) |
| F15 | App Insights → Log Analytics | App Insights keeps its data in the workspace | Inside Azure Monitor; no separate credential | Readers need Azure RBAC on the workspace or component | All of the above telemetry |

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
   the companion, long-polling `GET /api/capture-request` (F10), uploads a fresh screenshot
   (`/api/frames/{id}` or `/api/pageframes/{id}`). The broker validates it, stores it briefly in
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
- **Screenshots** must be PNG or JPEG (signature and header checked with managed StbImageSharp) with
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
