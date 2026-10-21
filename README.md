# Teams screen-aware support

A conventional Teams personal app with bot chat, a Live session tab, and a
connected browser screen-sharing companion.
The agent sees a screenshot only after an explicit analysis request. It cannot
control the desktop.

Live discoveries, known integration quirks, and the distinction between proven
behavior and pending checks are recorded in [Integration findings](docs/integration-findings.md).

## Architecture diagram

The diagram shows the **implemented local demo**, not the planned cloud hosting
described below: the .NET 10 agent and ASP.NET Core broker run locally behind Dev
Tunnels, Azurite holds text/session state, and the model deployment is in Azure.

![Local Teams support architecture and screenshot flow](docs/diagrams/architecture.svg)

View the [SVG](docs/diagrams/architecture.svg), use the
[PNG](docs/diagrams/architecture.png) in presentations, or edit the
[Excalidraw source](docs/diagrams/architecture.excalidraw).
The seven numbered steps show the complete screenshot request/response flow.
The browser never starts agent work, and the broker never invokes the agent.

## Hosting

- **Teams:** a Teams-managed bot registration routes personal-chat activities to
  the ASP.NET Core agent endpoint. The app package owns both the Chat and Live session tabs;
  it does not create an Agent 365 teammate user or an Azure Bot resource.
- **Foundry:** .NET 10 source bundle, raw Activity Protocol, and Microsoft 365
  Agents SDK. Teams is the only place to send messages or request analysis.
- **Existing Azure App Service:** the ASP.NET Core backend and built React UI in one
  code/ZIP deployment to your configured existing web app.
- **Azure Tables:** conversation bindings, text transcript, and command metadata.
  Screenshots are relayed transiently and never archived by this application.

Neither deployment needs Docker. The existing Foundry project and `gpt-5.4`
deployment are reused.

## Development

```sh
npm install
dotnet restore TeamsSupportAgent.sln
npm run build
npm run typecheck
npm test
```

Configure the variables in `.env.example` through your development environment or
App Service configuration. No development authentication bypass is provided.
The agent's SDK connection defaults live in `appsettings.json`; deployment-specific
values use standard .NET configuration overrides such as
`Connections__ServiceConnection__Settings__ClientId`. Foundry runs the agent on
port 8088 at `/activity/messages`, with `/readiness` and `/liveness` probes.
The authenticated `/api/messages` alias is retained for local Teams tooling.
Inside a Foundry session, `/activity/messages` relies on the isolated gateway's
`BotServiceRbac` authentication and supplies the bot identity to the SDK for
outbound replies. Outside Foundry, both message routes require a channel JWT.
The agent still checks the activity's tenant, user, and conversation before
accessing a support session.
Regenerate older `.env.local` files using `scripts/configure-local.py` below to
get the .NET connection keys and local `ClientSecret` authentication setting.
The embedded Teams tab uses Teams SSO. A sharing link is a five-minute,
single-use authorization code that the external browser exchanges for an
`HttpOnly`, session-scoped companion cookie; the Teams access token never leaves
the tab. A standalone page opened without a Teams sharing link retains MSAL as a
fallback. The .NET agent authenticates with the Teams-managed app credential,
and deployed services use Azure identities where supported.
Never put access tokens or reusable credentials into source files or sharing links.

For local Teams registration and packaging, start public HTTPS tunnels for ports
3000 and 8088, then use:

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

Package the deployable web app after building:

```sh
dotnet publish src/broker/dotnet/SupportWeb.csproj -c Release -o dist/web
(cd dist/web && zip -r ../web.zip .)
```

The publish output contains the ASP.NET Core broker and built React assets, but
not source dependencies, secrets, or local build output. Foundry builds the C#
project under `src/agent/dotnet` using the `dotnet_10` runtime and
`codeConfiguration` in `azure.yaml`.

## Deployment safety

Configure your existing App Service to host the companion on the .NET 10 runtime.
No new App Service Plan or Web App is created by this repository.
Build locally with `dotnet publish`, then use direct ZIP deployment. The React
workspace is compiled by the web project's MSBuild targets and published under
`wwwroot`; Node is a build-time tool only and is not required by the running app.

Provision the `SupportSessions` table before starting the broker; its startup
recovery reads that table. `infra/main.bicep` now declares it explicitly.
The companion enforces its own Entra token and session-cookie authentication.
Review any existing App Service authentication settings before deploying over
another application; do not change authentication without approval.

Do not use `azd down`: the resource group contains unrelated existing services.
The current Bicep references the existing App Service and configures its Linux
runtime as `DOTNETCORE|10.0`; it does not create a replacement site or plan.

Set deployment-specific values in your private `azd` environment before provisioning
or deploying: `AZURE_TENANT_ID`, `AZURE_LOCATION`, `SERVICE_BROKER_RESOURCE_NAME`,
`FOUNDRY_ACCOUNT_NAME`, `FOUNDRY_PROJECT_ENDPOINT`, `MODEL_ENDPOINT`,
`API_CLIENT_ID`, `TEAMS_APP_ID`, and `API_RESOURCE_URI`.
`AGENT_SUPPORT_AGENT_INSTANCE_IDENTITY_PRINCIPAL_ID` must identify the hosted
agent's service principal for the model-access role assignment. Identity output
variables in `azure.yaml` must match the identity created for your hosted agent.
The infrastructure outputs supply the broker URLs, storage endpoint, and broker
identity. No provisioning or deployment is performed by the cleanup process.

## Source and private local files

The checked-in Teams manifest is an illustrative sample with fictional IDs and
reserved example domains, not a sideload-ready package. Generate
`manifest/manifest.zip` with `scripts/package-teams.py` and your own IDs/endpoints.
Packaging writes the deployment manifest inside the ignored ZIP without replacing
the checked-in sample.

Keep credentials in user secrets or private environment configuration. Environment
files, Agent 365 generated configuration, `.azure/` deployment/emulator state,
archives, logs, and build outputs are excluded from Git. Do not upload the whole
working folder as a ZIP: ignored local files can contain credentials and real
support conversations. Share the Git repository instead.

## Behavior

Send `/share` in the personal Teams chat and open the single-use companion link.
The browser is already connected to that Teams user and support session; no
second sign-in is required. Click Start Sharing to choose the screen or window.
Send `/analyze` or use the agent's Analyze card button in Teams to authorize one fresh screenshot.
Ordinary text chat does not upload images.

The Live session tab and external sharing window also expose **Send screenshot
to Teams**. The sharing window can request the operation, but it never receives
a Teams or Graph token. The open Teams tab authorizes the request with Teams
SSO. The broker exchanges the Teams token through OAuth on-behalf-of and resolves
the signed-in user's installed app using `TEAMS_APP_ID` (the manifest's `id`,
not the bot or API client ID). Graph's installed-app `/chat` endpoint supplies the
personal chat ID; a personal static tab need not provide `context.chat.id`.
This requires delegated `TeamsAppInstallation.ReadForUser` and `ChatMessage.Send`
with consent. The broker then captures one fresh frame and posts the image.
It does not accept a destination chat ID from the browser.
The message is posted as the signed-in user,
and Teams wakes the agent through the ordinary inbound message Activity. Teams
does not expose a Graph-hosted inline image to this bot as a normal image
attachment, so the broker retains the captured bytes in memory for at most two
minutes under the returned Graph message ID. The Teams-woken agent claims that
matching frame once; no screenshot is written to application storage. This path
does not call or wake the agent process directly.

Users can also attach a PNG or JPEG directly to a Teams message. The agent
downloads trusted Connector attachments with channel authentication, validates
their bytes, type, dimensions, and size, and sends the image to the same vision
model path. Arbitrary attachment URLs are rejected.

The companion shows a read-only transcript and screenshot-post button; it has no
chat input. The button waits up to 60 seconds for the open Teams tab to authorize
the post; an expired request is cleared and shown as an error in both windows.
Graph calls have a 15-second timeout each. Failures are also visible in both
windows; after an uncertain send, check Teams before retrying to avoid duplicates.
Stop
Sharing ends capture but keeps text chat in Teams.
End Session deletes the app-owned transcript and invalidates pairing; it does not
delete copies already retained by Teams or the model provider.

The Live session Teams tab is the authenticated control and read-only transcript
surface. It uses Teams SSO to mint fresh sharing handoffs and observe session
state; it does not render video preview or capture controls. The external browser
is a capture-only satellite authorized by a short-lived cookie restricted to
the exact support session. After Start Sharing succeeds, it may remain open in
the background while the user returns to Teams and sends `/analyze`.

For a screenshot, the agent makes one authenticated HTTP request to the broker
and waits for the image response. The browser polls `/api/session` every second,
sees a pending capture, and uploads a fresh frame to `/api/frames/{captureId}`.
The broker returns those bytes to the waiting agent, which replies in the original
Teams turn. There is no broker-to-agent invocation, WebSocket, or SignalR service.
Chromium browsers use `ImageCapture.grabFrame()` to take the requested still
directly from the already-authorized display track; the video preview callback
remains a fallback.

## Verification status

The local app is registered as a Teams-managed conventional bot; `teams app
doctor` passes all registration, endpoint, manifest, and SSO checks. xUnit tests
cover broker state transitions, capture authorization, image validation, and
agent delivery fencing; Vitest continues to cover the React client.
An actual call to the configured `gpt-5.4` deployment successfully read a unique
code from a synthetic image. Both public tunnel health endpoints respond, and
unauthenticated message ingress is rejected. Uploading the generated
`manifest/manifest.zip` and completing the real Chat, tab-SSO, and screenshot
round trip remain interactive acceptance steps.

As of October 7, 2026, the .NET 10 migration builds and passes its automated
tests locally. The previously deployed companion served its health endpoint, UI,
assets, and public configuration successfully. Unauthenticated requests to
protected broker and internal APIs are rejected. Authenticated Foundry/Teams
integration and real browser screen-sharing acceptance remain required.
Private deployment records are intentionally not included in this repository.
