# Teams screen-aware support

A Teams personal app with bot chat, a **Live session** tab, and a browser
screen-sharing companion. The agent sees a screenshot only after an explicit
request and cannot control the desktop. An experimental browser extension can
also share a selected BBC page and its visible text for analysis.

## Architecture & hosting

- **Teams:** a Teams-managed bot registration routes personal-chat activities to
  the agent. The app package owns both the Chat and Live session tabs (no Agent
  365 teammate user or Azure Bot resource).
- **Agent (`src/agent/dotnet`):** .NET 10 ASP.NET Core app using the Microsoft
  365 Agents SDK and raw Activity Protocol, hosted on Foundry Hosted Agents
  (`dotnet_10`, `codeConfiguration` in `azure.yaml`, no Docker). Reuses an
  existing Foundry project and `gpt-5.4` deployment.
- **Broker & UI (`src/broker/dotnet`, `src/web`):** .NET 10 ASP.NET Core broker
  and React/TypeScript/Vite companion deployed together as a single ZIP to an
  existing Azure App Service.
- **Storage:** Azure Tables (Azurite locally) store conversation bindings, text
  transcripts, and command metadata. Screenshots are relayed transiently in
  memory and never archived by this application.

For a screenshot, the agent makes one authenticated HTTP call to the broker and
waits for the image response. The sharing browser polls `/api/session` every
second, sees a pending capture, and uploads a fresh frame to
`/api/frames/{captureId}`. The broker returns those bytes to the waiting agent,
which replies in the original Teams turn. There is no broker-to-agent
invocation, WebSocket, or SignalR service.

## Local development

```sh
npm install
dotnet restore TeamsSupportAgent.sln
npm run build
npm run typecheck
npm test
```

For Vite hot reload against a local broker, run
`npm run dev --workspace @teams-support/web` (proxies `/api` to
`http://127.0.0.1:3000`, or set `BROKER_ORIGIN`).

Configure variables from `.env.example` via your environment, user secrets, or
App Service settings. No development authentication bypass is provided. Agent
SDK defaults live in `src/agent/dotnet/appsettings.json`; override per
environment using standard .NET `__`-separated keys (e.g.
`Connections__ServiceConnection__Settings__ClientId`).

### Authentication boundaries

- **Agent ingress:** Foundry runs the agent on port `8088` at
  `/activity/messages` with `/readiness` and `/liveness` probes. Inside a
  Foundry session, `/activity/messages` relies on the isolated gateway's
  `BotServiceRbac` authentication and supplies the bot identity for outbound
  replies. Outside Foundry, both `/activity/messages` and the local
  `/api/messages` alias require a channel JWT. The agent always validates the
  activity's tenant, user, and conversation before accessing a session.
- **Companion & tab:** The embedded Teams tab uses Teams SSO. A sharing link
  carries a five-minute, single-use authorization code in the URL fragment that
  the external browser exchanges for a signed, `HttpOnly`, session-scoped
  cookie; the Teams access token never leaves the tab. A standalone page opened
  without a sharing link falls back to MSAL Browser 4 (PKCE).
- **Credentials:** The .NET agent authenticates with the Teams-managed app
  credential, and deployed services use Azure identities where supported. Never
  put access tokens or reusable credentials into source files or sharing links.

### Local Agents Playground

With `.env.local`, Azure CLI sign-in and the local broker and Azurite running,
start these in separate terminals:

```sh
python3 scripts/run-playground.py agent
python3 scripts/run-playground.py playground
```

Open `http://127.0.0.1:56150`. The Playground uses a separate loopback-only
agent on port 8089 with authenticated ingress and a mocked Teams user. It does
not require an Azure Bot Service. The model still runs in Azure. This does not
verify real Teams delivery or screen sharing.

### Experimental BBC page sharing

1. In Chrome or Edge, open the extensions page, enable developer mode, choose
   **Load unpacked**, and select this repository's `extension` folder. If it
   is already installed, reload it to pick up permission changes.
2. Open the paired support companion, click the extension once, check the
   displayed origin and choose **Connect this support companion**. Accept the
   browser's site-access prompt. Repeat only if the companion origin changes.
3. Open an HTTPS page on `bbc.com` or `www.bbc.com`. In the companion, click
   **Choose BBC page**, select the tab and click **Share selected page**.
4. Ask the agent to analyze. The extension sends a screenshot of the visible
   area, a full-page overview and up to 20,000 characters of page content,
   converted to Markdown inside the browser (raw HTML, form fields, hidden
   elements and link query strings are not sent). The last visible-area image
   is shown in the companion; it is not a live preview. Navigation or closing
   the selected page stops page sharing.

The prototype needs the powerful `debugger` and `tabs` permissions and site
access to BBC and the connected companion. It can see tab metadata locally but
lists only allowed BBC tabs in the companion. Developer Tools or another
debugger attached to the target tab can prevent capture. It does not click or
type. The overview is scaled to at most 1,920 pixels on its longest edge;
off-screen content may not yet be loaded, and pages over 16,000 CSS pixels
are rejected. Screenshots can include form values and cross-origin embedded
content. Page text can also be sensitive, even on an allowed URL: the
allowlist is not a data-loss-prevention guarantee. Page text is treated as
untrusted content, and neither screenshots nor page text are archived by this
app.

## Local Teams registration & sideloading

Start public HTTPS tunnels for ports `3000` (broker) and `8088` (agent), then
register, configure, and package `manifest/manifest.zip`:

```sh
teams app create --name "Teams Support" \
  --endpoint "https://<message-host>/api/messages" \
  --env .teams.env --teams-managed --sign-in-audience myOrg
python3 scripts/configure-identity.py --app-id <api-app-id> --url https://<web-host>
python3 scripts/configure-local.py --web-url https://<web-host> \
  --tenant-id <tenant-id> --api-client-id <api-app-id> \
  --teams-app-id <teams-manifest-app-id> \
  --api-env .api.env --bot-env .teams.env \
  --bot-principal-id <service-principal-object-id> \
  --model-endpoint https://<foundry-account-name>.openai.azure.com/openai/v1/
python3 scripts/package-teams.py --teams-app-id <teams-app-id> \
  --bot-client-id <teams-app-id> --api-client-id <api-app-id> \
  --web-url https://<web-host> --message-url https://<message-host>
```

Sideload `manifest/manifest.zip` (requires tenant custom app upload permission):

- **Teams UI:** **Apps** → **Manage your apps** → **Upload an app** → **Upload
  a custom app** → select `manifest/manifest.zip` → **Add** → **Open**.
- **CLI (`atk`):**
  ```sh
  npm install -g @microsoft/m365agentstoolkit-cli
  atk auth login
  atk install --file-path manifest/manifest.zip --scope Personal
  ```

If **Upload a custom app** is missing or greyed out, custom app upload is
disabled by tenant policy and requires a Teams admin.

## Deployment & safety

Package the broker and built React UI (compiled into `wwwroot` by MSBuild; Node
is build-time only) for ZIP deployment to your existing App Service:

```sh
dotnet publish src/broker/dotnet/SupportWeb.csproj -c Release -o dist/web
(cd dist/web && zip -r ../web.zip .)
```

- **Do not run `azd down`:** the resource group contains unrelated existing
  services. `infra/main.bicep` references the existing App Service (`DOTNETCORE|10.0`)
  and does not create a replacement site or plan.
- **Table prerequisite:** provision the `SupportSessions` table before starting
  the broker (`infra/main.bicep` declares it).
- **App Service auth & redirect URI:** the broker enforces its own Entra token
  and session-cookie auth; review existing App Service auth settings before
  deploying over another app. Set `PUBLIC_URL` to the final HTTPS origin and
  register `<PUBLIC_URL>/` as an Entra **SPA** redirect URI.
- **Required `azd` environment variables:** `AZURE_TENANT_ID`,
  `AZURE_LOCATION`, `SERVICE_BROKER_RESOURCE_NAME`, `FOUNDRY_ACCOUNT_NAME`,
  `FOUNDRY_PROJECT_ENDPOINT`, `MODEL_ENDPOINT`, `API_CLIENT_ID`,
  `TEAMS_APP_ID`, `API_RESOURCE_URI`, and
  `AGENT_SUPPORT_AGENT_INSTANCE_IDENTITY_PRINCIPAL_ID`.
- **Private files & sample manifest:** `manifest/manifest.json` is an
  illustrative sample with placeholder IDs/domains; `scripts/package-teams.py`
  writes your real manifest into the git-ignored `manifest/manifest.zip`. Never
  archive or share the whole working folder—ignored local files (`.env*`,
  `.azure/`, logs, zips) can contain credentials and real conversations.

## Usage & behavior

1. Send `/share` in personal Teams chat and open the single-use companion link
   (already bound to your session; no second sign-in required).
2. Click **Start Sharing** to pick a screen or window, then return to Teams.
3. Send `/analyze` or click the **Analyze** card button in Teams to authorize
   one fresh screenshot. Ordinary text chat does not upload images.
4. You can also attach a PNG or JPEG directly to a Teams message; the agent
   validates trusted Connector attachments and sends them to the same vision
   path (arbitrary URLs are rejected).

- **Send screenshot to Teams:** available in both the Live session tab and
  sharing window. The sharing window can queue a request (60-second expiry) but
  never receives a Teams or Graph token. The open Teams tab authorizes it via
  Teams SSO; the broker uses OAuth OBO (requiring delegated
  `TeamsAppInstallation.ReadForUser` and `ChatMessage.Send` with consent) to
  resolve the personal chat via `TEAMS_APP_ID`, capture one frame, and post it
  as the user (15-second Graph timeout per call). Because Teams does not pass
  Graph-hosted inline images to the bot as standard attachments, the broker
  retains the bytes in memory for up to 2 minutes under the Graph message ID for
  one-time claim by the Teams-woken agent.
- **Stop Sharing** ends capture and cancels pending requests while keeping text
  chat in Teams.
- **End Session** deletes the app-owned transcript and invalidates pairing; it
  cannot delete copies already retained by Teams or the model provider.

## Known caveats

- **Teams tab & Graph chat lookup:** personal static tabs do not reliably
  receive `context.chat.id`; the broker resolves the personal chat from the
  user's installation of `TEAMS_APP_ID` (the manifest `id`, not the bot or API
  client ID).
- **Analyze card callback metadata:** Teams may deliver Adaptive Card Analyze
  callbacks labelled `groupChat` for the same personal conversation ID. The
  agent accepts this only when the card's session ID matches the same tenant,
  user, and previously validated personal conversation.
- **Tab SSO consent:** preauthorizing Teams desktop/web clients on the API app
  does not grant tenant consent; `access_as_user` still requires tenant admin
  consent for embedded tab SSO.
- **Background capture:** Chromium uses `ImageCapture.grabFrame()` so capture
  works after returning to Teams, with `requestVideoFrameCallback` as fallback.
  An unchanged or suspended screen that produces no fresh frame fails visibly
  rather than sending stale pixels.
- **MSAL 4:** kept intentionally over MSAL 5 because MSAL 5's BroadcastChannel
  popup bridge has cross-origin iframe storage-partition limits.
- **Broker restarts:** restarting the broker stops sharing and invalidates
  pending captures; click **Start Sharing** again afterward.
- **Uncertain sends:** after a failed or timed-out screenshot post, check Teams
  before retrying to avoid duplicates.
- **Verification boundary:** automated tests, healthy endpoints, and the local
  Playground do not prove real Teams delivery or end-to-end browser screen
  sharing; test with a sideloaded `manifest/manifest.zip`.
