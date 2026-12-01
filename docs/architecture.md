# Architecture

![Teams support architecture](architecture.png)

Edit the [draw.io source](architecture.drawio) and re-export the PNG when this changes.
Where every piece of data is stored, and for how long, is in [Where data is persisted](data-and-telemetry.md).

## Components

| Component | Code | Runs on | Identity |
| --- | --- | --- | --- |
| **Orchestrator** (Teams bot) | `src/agent/dotnet` | App Service web app `teams-support-orch-*` (.NET 10) | User-assigned MI `teams-support-orchestrator` |
| **Broker API + companion SPA** | `src/broker/dotnet`, `src/web` | App Service web app `teams-support-*` (same plan, VNet-integrated) | User-assigned MI `teams-support-broker` |
| **Screen Specialist** | `src/screen-agent/dotnet` | Foundry hosted agent `teams-support-screen-specialist` (Responses protocol) | Foundry agent identity |
| **Browser extension** (optional) | `extension/` | Edge/Chrome MV3, loaded unpacked | none (talks only to the companion tab) |
| **Model** | – | Azure OpenAI `gpt-5.4`, GlobalStandard 150K TPM | – |
| **Storage** | – | Storage account `tssupport*`: Table `SupportSessions`, Blob `support-screenshots` | – |

The orchestrator is a Microsoft Agent Framework **Magentic** workflow: a `SupportManager`
coordinates `SupportAdvisor` (general IT guidance, in-process) and `ScreenSpecialist`
(a proxy that calls the hosted agent over the Responses API). Only the specialist sees
screenshots; images never enter the orchestrator's transcript.

## How a request flows

1. **`/share`** in the Teams 1:1 chat. Bot Service posts the activity to the orchestrator
   `/api/messages`. The orchestrator binds the Teams user and conversation to a support
   session (`POST /internal/bind`) and replies with a card linking to the companion.
2. **Pairing.** The Live session tab (Teams SSO) or the card link carries a five-minute,
   single-use pairing code. The companion redeems it (`/api/handoff/redeem`) for an
   `HttpOnly` cookie bound to that tenant and user. The Teams token never leaves the tab.
3. **Start sharing.** The companion captures a screen or window with `getDisplayMedia`. With the
   extension, it can instead share one allowed browser tab (CDP screenshot plus page text).
4. **`/analyze`** (or the card's Analyze button) creates a command. The orchestrator claims
   it and calls the specialist with `metadata.support_capture_authorized=true` plus the
   stored `previous_response_id`.
5. The specialist calls the broker's MCP tool `capture_shared_screen`. The broker records a
   pending capture, and the companion (polling `/api/session` every second) uploads a fresh
   frame to `/api/frames/{id}` or `/api/pageframes/{id}`. The broker stores it briefly in Blob, returns
   it in the MCP result, then deletes it.
6. The specialist sends the image(s) and page text to `gpt-5.4` and answers. The orchestrator
   completes the command, saves the specialist's response id, and replies in the original Teams
   conversation, subject to the delivery fence: stale or stopped commands are not delivered.

**Stop sharing** ends capture. **End session** deletes the broker's session row, which holds the
transcript, pairing and response id. It does not delete Foundry-stored conversation state; see
the persistence doc.

## Calls and authorization

| # | Caller → callee | Protocol | How the caller authenticates | How the callee authorizes |
| --- | --- | --- | --- | --- |
| 1 | Teams → Azure Bot Service | Teams service | User's Teams sign-in | Teams app installed for the user (personal scope) |
| 2 | Bot Service → orchestrator `/api/messages` | Activity Protocol, HTTPS | Bot Framework JWT | M365 Agents SDK JWT validation (audience = orchestrator MI client id); then tenant, user and conversation checks |
| 3 | Orchestrator → Bot Connector (replies) | HTTPS | Orchestrator MI (`AuthType=UserManagedIdentity`) | Bot Service, `msaAppType=UserAssignedMSI` |
| 4 | Orchestrator → broker `/internal/*` | HTTPS REST | MI token for `{API_CLIENT_ID}/.default` | Broker: app-only token (no `scp`) whose `oid` is `AGENT_PRINCIPAL_ID` and `azp` is `AGENT_CLIENT_ID` |
| 5 | Orchestrator → Specialist | Foundry Responses API | MI token for `https://ai.azure.com/.default` | **Azure AI User** on the Foundry project |
| 6 | Orchestrator → `gpt-5.4` | Responses API (stored output off) | MI token for `https://cognitiveservices.azure.com/.default` | **Cognitive Services OpenAI User** on the Foundry account |
| 7 | Specialist → broker MCP `/internal/mcp` | MCP streamable HTTP (`2025-06-18`), through the AI Gateway | Agent identity token for the gateway; the gateway then calls the broker with its own MI | Broker: gateway MI listed in `ADDITIONAL_SERVICE_PRINCIPAL_IDS`. The tool runs only if the orchestrator authorized capture for that command |
| 8 | Specialist → `gpt-5.4` | Responses API (stored output off) | Agent identity token for `https://cognitiveservices.azure.com/.default` | **Cognitive Services OpenAI User** |
| 9 | Teams tab → broker `/api/*` | HTTPS | Teams SSO token, scope `access_as_user` on the API app | Broker: delegated token with `access_as_user`; owner = token `tid` + `oid` |
| 10 | Companion page load | HTTPS | Entra sign-in (App Service Easy Auth) | Easy Auth on the page; `/api/*`, `/internal/*`, `/healthz` are excluded and authenticated by the app |
| 11 | Companion → broker `/api/*` | HTTPS, private network | `support_companion` cookie (HMAC-signed with `COMPANION_SESSION_SECRET`; `HttpOnly`, `Secure`, 2 h) | Broker verifies signature and expiry; owner bound to `tid` + `oid` |
| 12 | Extension ↔ companion | `window.postMessage` via a content-script bridge | Extension accepts only the companion origin the user connected | Captures only the tab the user selected, on allow-listed hosts |
| 13 | Broker → Table and Blob storage | HTTPS via private endpoints | Broker MI | **Storage Table / Blob Data Contributor**; shared keys and public access disabled |
| 14 | Services → Application Insights | OTLP / Azure Monitor | Each service's MI (local auth disabled) | **Monitoring Metrics Publisher** on the component. The specialist exports through the Foundry project's App Insights connection |

All three services run as their own identity, not as the end user. The model and the
specialist never see the user's token; user identity reaches the broker only through the
session binding (`tid`/`oid` from the Teams activity).

## Not managed by this repo's Bicep

The VNet, private endpoints, private DNS zones, firewall and AI Gateway exist in Azure but
are not declared in `infra/`. The same applies to the gateway's MCP API and the specialist
identity's model role. Recreate them separately in a new environment.
