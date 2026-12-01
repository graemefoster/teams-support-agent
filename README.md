# Teams screen-aware support

A Teams personal app for IT support. Users chat with a support bot, and when they explicitly
share their screen, a Foundry-hosted **Screen Specialist** can look at it. The agent sees a
screenshot only after the user starts sharing **and** asks for analysis (`/analyze` or the
Analyze button). It cannot control the device.

![Teams support architecture](docs/architecture.png)

| Doc | What it covers |
| --- | --- |
| [Architecture](docs/architecture.md) | Numbered nodes and flows, request flow, authentication and authorization |
| [Where data is persisted](docs/data-and-telemetry.md) | Every store, retention, telemetry and access |
| [Screenshot capture options](docs/screenshot-persistence-options.md) | Capture-method decision matrix (getDisplayMedia, extension/CDP, native client) and admin-policy constraints |
| [Design option: proactive screen watching](docs/proactive-watch-option.md) | Not built. Opt-in watching: the companion detects screen changes and the assistant messages the user proactively |

## Repository layout

| Path | What |
| --- | --- |
| `src/agent/dotnet` | Orchestrator: Teams bot (M365 Agents SDK) with a MAF Magentic workflow (`support-agent` in `azure.yaml`) |
| `src/screen-agent/dotnet` | Screen Specialist, Foundry hosted agent (`screen-specialist`) |
| `src/broker/dotnet` | Broker API behind App Service Easy Auth: sessions, capture relay, MCP tool (`broker`) |
| `src/web` | React companion SPA, built into the broker's `wwwroot` |
| `extension/` | Optional Edge/Chrome extension for sharing one allowed browser tab plus its page text |
| `infra/` | Bicep for `azd provision` (`main.bicep`, `orchestrator.bicep`, `monitoring.bicep`, `foundry-appinsights.bicep`); `foundation.bicep` for a fresh environment |
| `manifest/` | Sample Teams manifest (fictional IDs); generate a real package with `scripts/package-teams.py` |
| `scripts/` | Identity/local configuration, Teams packaging, local Playground launcher |
| `tests/` | xUnit (agent, specialist, broker), playground launcher tests |

## Using it

1. In the Teams chat, send `/share` and open the companion link. Sign in with the same Entra
   account you use in Teams (App Service Easy Auth); the companion finds your session by your
   tenant and user ID.
2. Click **Share a browser tab** and pick a tab, window or screen. To share a BBC tab with the
   extension instead, use **Choose BBC page**. Starting in another window takes over sharing.
3. Send `/analyze` or click **Analyze**. One fresh screenshot is captured and the specialist answers in
   Teams. Follow-up questions reuse the specialist's written observations; screenshots are dropped
   from its history after each turn, so send `/analyze` again for a fresh look.
4. **Stop sharing** ends capture. **End session** deletes the app's session row.

## Build and test

```sh
npm install
dotnet restore TeamsSupportAgent.sln
npm run build
npm test          # dotnet tests, web Vitest, playground and extension tests
```

Blob integration tests are skipped unless `SUPPORT_TEST_BLOB_CONNECTION_STRING` is set
(for example `UseDevelopmentStorage=true` with Azurite running).

## Run locally (Agents Playground)

Needs .NET 10, Python 3, Node, Azure CLI, Azurite and `agentsplayground`. Your Azure CLI identity
needs **Cognitive Services OpenAI User** on the model account.

```sh
npm run start:playground   # options: -- --dotnet /path/to/dotnet  -- --playground-port 56151
```

The launcher reads `TENANT_ID`, `MODEL_ENDPOINT` and `MODEL_DEPLOYMENT` from `.env.local` or the
environment. It runs every service on loopback with an in-memory Azurite and a **single
simulated user**; only model inference goes to Azure. Open `http://localhost:56150`, send
`/share`, open the companion, start sharing, then send `/analyze`. Logs go to `.azure/playground`.
The simulation endpoint only works in Development mode from loopback. `/api/messages` keeps its
JWT rules. Without Easy Auth, the local broker treats same-origin loopback requests to `/api` as the
simulated user `LOCAL_USER_ID` (default: the Playground's `Playground:UserId`; set both with
`--playground-user-id`) in tenant `LOCAL_TENANT_ID` (default `TENANT_ID`), and accepts
`Authorization: Bearer $LOCAL_SERVICE_TOKEN` on `/internal` from loopback. Neither applies outside
local mode (`SUPPORT_LOCAL=1` or Development) or when Easy Auth is enabled.

## Deploy

Deployment uses `azd` with a private environment under `.azure/<env>/` (not committed).

```sh
azd provision              # infra/main.bicep (+ orchestrator, monitoring, Foundry App Insights connection)
azd deploy broker          # .NET 10 + React, ZIP deploy to App Service
azd deploy support-agent   # orchestrator, ZIP deploy to App Service
azd deploy screen-specialist   # Foundry hosted agent (remote container build)
```

Required environment values: `AZURE_TENANT_ID`, `AZURE_LOCATION`, `AZURE_RESOURCE_GROUP`,
`SERVICE_BROKER_RESOURCE_NAME`, `FOUNDRY_ACCOUNT_NAME`, `FOUNDRY_PROJECT_ENDPOINT`,
`AZURE_AI_PROJECT_ID`, `MODEL_ENDPOINT`, `API_CLIENT_ID`, `API_RESOURCE_URI`,
and `SCREEN_SPECIALIST_URL`. For a
brand-new environment, deploy `infra/foundation.bicep` first (`az deployment sub what-if`, then
`create`) and copy its outputs into the azd environment.

Not in Bicep, so create these separately: the VNet, private endpoints and DNS for storage, the
broker's VNet integration and, if used, the AI Gateway MCP API in front of the broker. See [Architecture](docs/architecture.md#not-managed-by-this-repos-bicep).
Do not run `azd down` against a shared resource group.

### Entra and Teams package

```sh
python3 scripts/configure-identity.py --app-id <api-app-id> --url https://<broker-host>
python3 scripts/package-teams.py --teams-app-id <teams-app-id> \
  --bot-client-id <ORCHESTRATOR_CLIENT_ID> \
  --web-url https://<broker-host> --message-url https://<orchestrator-host>
```

Upload `manifest/manifest.zip` in Teams (**Apps → Manage your apps → Upload a custom app**).
This needs custom-app upload permission in the tenant.

`configure-identity.py` sets the Easy Auth redirect URI (`https://<broker-host>/.auth/login/aad/callback`),
ID token issuance and v2 access tokens on the API app registration. Easy Auth protects every broker
route except `/healthz`; the broker then allows signed-in users of `TENANT_ID` on `/api` and only the
orchestrator (`AGENT_PRINCIPAL_ID`), `ADDITIONAL_SERVICE_PRINCIPAL_IDS` and `DEV_SERVICE_USER_IDS` on
`/internal`.

### Browser extension

Load `extension/` unpacked in Edge or Chrome (developer mode). In the companion page, click the
extension and choose **Connect this support companion**. It can share HTTPS `bbc.com` tabs only
(allow-list in `extension/policy.js`). It sends the visible area at device resolution, a
full-page overview (longest edge at most 1,920 px) and up to 20,000 characters of page text as
Markdown. It needs the `debugger` permission, which can be blocked by policy; see the capture
options doc.

## Secrets and private files

Keep credentials in user secrets or the private azd environment. `.env*`, `.azure/`, logs,
archives and build output are git-ignored. Do not share the working folder as a ZIP; share the
repository.
