# Teams screen-aware support

A Teams personal app with bot chat, a **Live session** tab, and a browser
screen-sharing companion. The agent sees a screenshot only after an explicit
request and cannot control the desktop. An experimental browser extension can
also share a selected BBC page and its visible text for analysis.

Live discoveries, known integration quirks, and the distinction between proven
behavior and pending checks are recorded in [Integration findings](docs/integration-findings.md).

## Architecture diagram

The diagram shows the **implemented local demo**, not the planned cloud hosting
described below: the .NET 10 agent and ASP.NET Core broker run locally behind Dev
Tunnels or ngrok, Azurite holds text/session state and short-lived screenshot
blobs, and the model deployment is in Azure. The existing diagram predates the
Blob-backed screenshot relay.

![Local Teams support architecture and screenshot flow](docs/diagrams/architecture.svg)

View the [SVG](docs/diagrams/architecture.svg), use the
[PNG](docs/diagrams/architecture.png) in presentations, or edit the
[Excalidraw source](docs/diagrams/architecture.excalidraw).
The seven numbered steps show the complete screenshot request/response flow.
The browser never starts agent work, and the broker never invokes the agent.

## Hosting

- **Teams:** the hosted deployment creates an Azure Bot with a Teams channel,
  bound to the hosted agent identity. Local tooling can use a Teams-managed bot
  registration instead. The app package owns both the Chat and Live session tabs;
  it does not create an Agent 365 teammate user.
- **Foundry:** .NET 10 source bundle, raw Activity Protocol, and Microsoft 365
  Agents SDK. Teams is the only place to send messages or request analysis.
- **Azure App Service:** the ASP.NET Core backend and built React UI in one
  code/ZIP deployment to your configured web app.
- **Azure Tables:** conversation bindings, text transcript, and command metadata.
- **Private Blob Storage:** short-lived screenshots, deleted after the agent
  validates and acknowledges receipt. Azurite supplies both storage services locally.

Neither deployment needs Docker. The normal deployment reuses a Foundry project
and `gpt-5.4` deployment; the foundation template can create them for a fresh
environment.

## Local development

```sh
npm install
dotnet restore TeamsSupportAgent.sln
npm run build
npm run typecheck
npm test
```

Configure the variables in `.env.example` through your development environment or
App Service configuration. The production Activity endpoints always require
their normal authentication; the optional local Playground transport is separate.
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

### Local Microsoft 365 Agents Playground

With .NET 10, Python 3, Node, Azure CLI, Azurite, and `agentsplayground`
installed, run:

```sh
npm run start:playground
```

The launcher reads only `TENANT_ID`, `MODEL_ENDPOINT`, and `MODEL_DEPLOYMENT`
from `.env.local` or your environment. Azure CLI must already be signed in to
that tenant with model access. No real bot credentials, tunnel, or registration
changes are needed. Use `-- --dotnet /path/to/dotnet` to select an installation
with the .NET 10 runtime, or `-- --playground-port 56151` if port 56150 is occupied.
Existing listeners are never stopped.
The CLI identity needs model data-plane access, such as **Cognitive Services
OpenAI User** on the model account. The launcher never grants roles; a newly
approved assignment can take several minutes to propagate.

Open `http://localhost:56150`, send `/share` in Personal Chat, and click
**Open support companion**. In the companion, click **Start sharing** and
choose a screen or window; then send `/analyze` in Playground. Keep the companion
open. Stop sharing or End session when finished. Localhost is a browser secure
context; the companion keeps its `Secure`, `HttpOnly`, session-scoped cookie.
Use Chrome or Edge for screen capture.
If an earlier sharing window was closed without stopping, click **Stop sharing**
before starting again.

This is an explicitly enabled, **single simulated user** test transport, not
Teams authentication. Playground's displayed persona does not change the
configured simulated identity. `/me` and delegated Graph sign-in still require
Teams. `/api/messages` and `/activity/messages` retain their existing JWT rules.
The simulation endpoint requires local Development mode and rejects remote,
forwarded, or non-loopback-origin requests.

The launcher builds the app and runs all application services on loopback.
Only model inference uses Azure. It uses an isolated, in-memory Azurite account
on ports 11000-11002; stopping the launcher discards its storage data. Ctrl+C
stops only its child processes. Private local logs are under `.azure/playground`;
Playground telemetry and event recording are disabled. The installed Playground
CLI has no listen-host option, so a process-local Node preload restricts its
otherwise unspecified TCP listeners to loopback.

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

### Increment 1: local screenshot persistence

The existing `/share` and `/analyze` flow now persists each validated image in
Azurite's private `support-screenshots` container. The agent validates the full
image response before acknowledging receipt, and the broker deletes the blob
before the image is sent to the model. Stop, End, completion, and failure also
delete remaining images for that session. Deploy the agent and broker changes
together; the capture response now requires an `X-Capture-Id` header and a
receipt acknowledgement.

Start Azurite locally, then run the broker and agent with your existing local
configuration (`SUPPORT_LOCAL=1`). Azurite must provide Blobs on port 10000 and
Tables on port 10002. With Node 26, the currently installed Azurite may require
a compatible Node runtime; this command leaves the global Node installation
unchanged:

```sh
npm exec --yes --package=node@22 -- azurite --skipApiVersionCheck --disableTelemetry --location .azure/azurite
```

Non-secret defaults live in the broker's `appsettings.json`:
`Storage:DevelopmentConnectionString=UseDevelopmentStorage=true`,
`Screenshots:ContainerName=support-screenshots`, five-minute retention, and a
one-minute cleanup sweep. Override nested settings with standard `__` environment
variables. Expired images cannot be read, even before a sweep deletes them.
If immediate deletion fails or a process crashes, blob metadata carries its
expiry so a subsequent sweep can remove it. Physical deletion can be delayed
by storage outages; expiry is not a storage-service deletion guarantee.

To try it, start sharing and request `/analyze` in Teams as before. Image blobs
may be visible only briefly before the agent acknowledges them. Open the
container in Azure Storage Explorer, or run the integration tests to observe
the persisted-before-acknowledgement state deterministically:

```sh
SUPPORT_TEST_BLOB_CONNECTION_STRING='UseDevelopmentStorage=true' \
  dotnet test tests/SupportWeb.Tests/SupportWeb.Tests.csproj /bl:{}
```

These tests create and delete their own private containers; without the
connection-string variable they are explicitly skipped. Unit tests still run.
This increment remains **single-broker only**: shared capture coordination and
Magentic are subsequent increments in [the implementation plan](docs/plan.md).
The local Playground transport above exercises the same sharing flow with a
simulated identity. Ngrok can expose the authenticated bot for real Teams
testing; outside localhost, the companion needs an HTTPS origin for screen
capture and its secure cookie.

Cloud deployment additionally requires `Screenshots__ServiceUri` pointing to
a dedicated ephemeral Blob account, a precreated private container, and
managed-identity Blob data access. Disable soft delete, versioning, snapshots,
and backups for that dedicated image account if deleted copies must not be
retained. Cloud infrastructure for this increment has not been provisioned.

For local Teams registration and packaging, start public HTTPS tunnels for ports
3000 and 8088, then use:

```sh
teams app create --name "Teams Support" \
  --endpoint "https://<message-host>/api/messages" \
  --env .teams.env --teams-managed --sign-in-audience myOrg
python3 scripts/configure-identity.py --app-id <api-app-id> --url https://<web-host>
python3 scripts/configure-local.py --web-url https://<web-host> \
  --tenant-id <tenant-id> --api-client-id <api-app-id> \
  --bot-env .teams.env \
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

## Bot SSO and delegated Graph

The `/me` command uses the Agents SDK's `graph` user-authorization handler to call
Graph with delegated `User.Read`. Ordinary chat and capture commands do not require
Graph sign-in. The returned profile must match the Teams sender's Entra object ID;
tokens are never returned to chat, the companion, or logs. `/signout` clears the
bot's cached Graph authorization after a completed sign-in.

Reuse the companion API registration for the Azure Bot OAuth connection:

```sh
python3 scripts/configure-identity.py --app-id <api-app-id> \
  --url https://<web-host> --bot-client-id <hosted-bot-id>
python3 scripts/configure-bot-sso.py --subscription <subscription-id> \
  --resource-group <resource-group> --bot-name <azure-bot-name> \
  --app-id <api-app-id> --tenant-id <tenant-id> \
  --resource-uri api://<web-host>/botid-<hosted-bot-id>
python3 scripts/package-teams.py --teams-app-id <teams-app-id> \
  --bot-client-id <hosted-bot-id> --api-client-id <api-app-id> \
  --web-url https://<web-host> --message-url https://<message-host> \
  --bot-sso --version 2.2.0
```

An existing matching `AAD v2 with Federated Credentials` connection is preserved
by the configuration script without requiring an OAuth client secret. Configure
the SSO app's federated credential to trust Bot Service Token Store and use the
same unique identifier in the connection. Federation changes the connection's
client authentication, not the Teams token audience, Graph consent, or agent code.
See [Bot Service federated user authorization](https://learn.microsoft.com/en-us/microsoft-365/agents-sdk/azure-bot-user-authorization-federated-credentials).
The broker does not need an OAuth client secret.

For creation of a secret-backed connection, supply `API_CLIENT_SECRET` securely
to the OAuth configuration script; do not put
it in command arguments or the agent's settings. The script uses an owner-only
temporary request file and removes it afterward. The identity script adds the
Bot Framework OAuth web redirect and `User.Read`, retaining existing Graph
permissions, scopes, and preauthorized clients. Existing tab resource URIs are
retained during migration.

Set the broker's `API_RESOURCE_URI` and the AZD environment's corresponding value
to `api://<web-host>/botid-<hosted-bot-id>`. This URI must match the manifest's
`webApplicationInfo.resource`, an exposed API identifier URI, and the OAuth
connection's token exchange URL. `webApplicationInfo.id` remains the API app ID,
not the hosted bot ID. The package includes `token.botframework.com`.

Deploy the updated agent and upload the new Teams package, then send `/me`.
The first attempt may require consent or interactive sign-in; tenant policy may
require administrator approval. A readiness probe cannot verify end-user SSO:
success is the bot replying with a matching Graph profile in the real Teams chat.

## Deployment safety

For a fresh deployment, `infra/foundation.bicep` creates a dedicated resource
group, Linux B1 App Service plan and web app, broker identity, Foundry account,
project, and `gpt-5.4` deployment. Validate and preview this subscription-scoped
template before deploying it:

```sh
az deployment sub what-if --location australiaeast \
  --template-file infra/foundation.bicep \
  --parameters location=australiaeast resourceGroupName=<dedicated-resource-group> \
    principalId=<developer-object-id> environmentName=<azd-environment>
az deployment sub create --name teams-support-foundation --location australiaeast \
  --template-file infra/foundation.bicep \
  --parameters location=australiaeast resourceGroupName=<dedicated-resource-group> \
    principalId=<developer-object-id> environmentName=<azd-environment>
```

Record the foundation outputs in the private `azd` environment before running
`azd provision`: `SERVICE_BROKER_RESOURCE_NAME`, `FOUNDRY_ACCOUNT_NAME`,
`FOUNDRY_PROJECT_ENDPOINT`, `AZURE_AI_PROJECT_ID`, `MODEL_ENDPOINT`, `BROKER_URL`,
and `PUBLIC_URL`. Set `AZURE_RESOURCE_GROUP` to the same dedicated group.
For the first provision, set
`AGENT_SUPPORT_AGENT_INSTANCE_IDENTITY_PRINCIPAL_ID` to an empty value: the
agent's model role is deferred until its identity exists. After the first agent
deployment records that identity, rerun `azd provision` and verify the model
role. Redeploy `support-agent` so its SDK connection client ID resolves to the
generated identity before sending Teams messages.
Configure the API ID plus private `COMPANION_SESSION_SECRET`; the secret is
forwarded to the broker without being embedded in its package.
Rebind the API application's identifier
URI and browser redirect to the new web URL, then regenerate the Teams package
using the deployed hosted agent's bot identity. Existing registrations and
delegated consent are not replaced by the foundation template.

Configure your existing App Service to host the companion on the .NET 10 runtime.
The normal `infra/main.bicep` deployment does not create a new plan or web app;
only the explicitly selected foundation template does.
Build locally with `dotnet publish`, then use direct ZIP deployment. The React
workspace is compiled by the web project's MSBuild targets and published under
`wwwroot`; Node is a build-time tool only and is not required by the running app.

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

Do not use `azd down` against a reused shared resource group: it can contain
unrelated existing services.
The current Bicep references the existing App Service and configures its Linux
runtime as `DOTNETCORE|10.0`; it does not create a replacement site or plan.

Set deployment-specific values in your private `azd` environment before provisioning
or deploying: `AZURE_TENANT_ID`, `AZURE_LOCATION`, `SERVICE_BROKER_RESOURCE_NAME`,
`FOUNDRY_ACCOUNT_NAME`, `FOUNDRY_PROJECT_ENDPOINT`, `MODEL_ENDPOINT`,
`API_CLIENT_ID` and `API_RESOURCE_URI`.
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

Screenshots use only the authenticated companion-to-agent back-channel. There
is no screenshot-post button or Graph image-posting endpoint. Teams image
attachments are not processed; the agent directs users to `/share` and
`/analyze` instead. The broker no longer requires `ChatMessage.Send`,
`TeamsAppInstallation.ReadForUser`, or an OAuth client secret. Existing Entra
permission grants are not automatically revoked by configuration scripts.

The companion shows a read-only transcript and capture controls; it has no chat
input. Stop Sharing ends capture but keeps text chat in Teams.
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

The current relay uses process-local capture waiters and requires a single
broker instance. Multi-instance scale-out needs shared capture coordination and
startup recovery that does not cancel other instances' active sessions.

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
