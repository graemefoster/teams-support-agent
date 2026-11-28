# Implementation

## Built components

The .NET 10 hosted agent uses ASP.NET Core and the Microsoft 365 Agents SDK to
handle Teams activities and channel delivery. The reasoning loop uses the
OpenAI-compatible Azure model API directly; it does not need an additional
orchestration framework for this single-model workflow.

The ASP.NET Core broker authenticates user and service JWTs separately,
maintains owner-bound support sessions in Azure Tables, and relays on-demand
screenshots through a short-lived private Blob container (Azurite locally).
The Teams tab keeps its Entra token and mints a single-use
browser handoff. The external React companion exchanges that code for an
`HttpOnly` cookie restricted to one support session, then supplies local video
preview, Start Sharing, Stop, and the mirrored transcript. Messages and analysis
requests originate only in Teams, or its explicitly enabled local Playground
simulation during development.

For local development, Teams Developer CLI creates a Teams-managed conventional
bot registration. It supplies the Entra app identity and routes activities to
the public `/api/messages` endpoint without provisioning an Azure Bot resource.
The Live session tab and standalone companion use a separate Entra API app with
a domain-bound resource URI, `api://<tab-host>/<api-app-id>`. That API exposes
`access_as_user`, preauthorizes the Teams desktop and web clients, and requires
tenant admin consent before embedded Teams SSO can acquire the scope without an
interactive consent block.

```mermaid
flowchart LR
    Teams[Teams personal chat] e1@--> Activity[Foundry Activity endpoint]
    Activity e2@--> Agent[.NET 10 Microsoft 365 Agents SDK]
    Agent e3@--> Model[Existing gpt-5.4 deployment]
    Model --> Agent
    Agent --> Teams
    Browser[React browser companion] e4@-- Poll session and upload requested frame --> Web[Existing App Service: ASP.NET Core broker]
    Agent e5@-- Authenticated screenshot request --> Web
    Web -- Image bytes in the same HTTP response --> Agent
    Web <--> Tables[Azure Tables: text and metadata]
    Web e6@<--> Blobs[Private Blobs: expiring screenshots]
    classDef animated stroke-dasharray: 9,5,stroke-dashoffset: 900,animation: dash 30s linear infinite;
    class e1,e2,e3,e4,e5,e6 animated;
```

```mermaid
flowchart TD
    Ask[User sends /analyze or clicks the Teams Analyze card] e1@--> Request[Agent opens capture HTTP request]
    Request --> Pending[Broker records pending capture and waits]
    Pending --> Poll[Sharing browser polls session once per second]
    Poll --> Preview[Browser captures a fresh frame]
    Preview e2@--> Memory[Short-lived private Blob relay]
    Memory --> Response[Broker returns image in the waiting HTTP response]
    Response --> Receipt[Agent validates image and acknowledges receipt]
    Receipt --> DeleteImage[Broker deletes screenshot blob]
    DeleteImage e3@--> Vision[Agent sends image input to vision model]
    Vision --> Answer[Text answer]
    Answer --> History[Application transcript]
    Answer --> Delivery[SDK reply into the original Teams conversation]
    Stop[Stop Sharing] --> Cancel[Invalidate capture generation and pending delivery]
    End[End Session] --> Delete[Delete application transcript and invalidate pairing]
    classDef animated stroke-dasharray: 9,5,stroke-dashoffset: 900,animation: dash 30s linear infinite;
    class e1,e2,e3 animated;
```

## Hosting decisions

- The Foundry agent deploys as a .NET 10 C# application with
  `SupportAgent.dll` as its entry point. It has no Dockerfile.
- UI and broker publish together to the user-selected existing App Service.
  The ASP.NET Core publish output contains
  `SupportWeb.dll` and the compiled React application under `wwwroot`.
- The earlier Container Apps and registry design was superseded. Current Bicep
  provisions only the supporting storage/identity and reads the existing web app.
  Any resources created by the earlier in-flight foundation deployment need
  inventory; removing resource declarations does not delete existing resources.
- Existing web-app configuration is .NET 10 on a Linux App Service plan. The
  .NET rewrite has been built and published locally, but has not been deployed
  over the currently running application.

## Contracts and behavior

The embedded Live session tab requests its API token from TeamsJS. It creates a
high-entropy authorization code stored only as a hash, valid for five minutes
and one redemption. The code is carried in the URL fragment so it does not enter
HTTP access logs or referrers. Redemption creates a signed, `Secure`, `HttpOnly`,
`SameSite=Lax` cookie containing tenant, user, expiry, and the exact support
session ID. The cookie cannot move to a replacement session for the same user.
Standalone pages without a handoff retain MSAL as an explicit fallback.

Browser and service identities use separate authorization checks. Only the agent
can create commands through the broker's authenticated internal binding route.
There is no browser command endpoint or broker-to-agent invocation/authentication
path. The broker's Azure identity is still needed for Table Storage access.

Conversation events are synchronized by authenticated polling. This deliberately
simplifies the planned SSE transport for the single-user demo and avoids putting
bearer tokens in EventSource URLs. A poll alone does not capture or upload frames:
the browser uploads only when the response contains a new `pendingCapture`.
No WebSocket or SignalR service is used.

The Teams tab intentionally omits preview and capture controls. It launches the
sharing app, displays status, and mirrors the transcript. The external browser
calls `getDisplayMedia()` only from the user's Start Sharing gesture, then uses
`ImageCapture.grabFrame()` to obtain a requested still from the live display
track even after the user returns to Teams. A video-frame callback is retained
as fallback, and pending requests retry until the broker's capture deadline.

Capture authorization is deterministic: `/analyze`, the Teams Analyze card action, or
explicit supported screen-analysis commands. Ambiguous ordinary messages do not
silently authorize screenshots. Browser frame capture waits for a fresh decoded
frame and fails rather than reusing stale pixels.

Screenshots use only the authenticated companion-to-agent back-channel.
Screenshot posting through Microsoft Graph and ingestion of Teams image
attachments have been removed. The agent directs image-attachment senders to
the sharing companion and `/analyze`; only text replies are sent to Teams.
The broker does not require a Graph OAuth client secret or image-posting scopes.

App limits: one pending analysis per user, JPEG/PNG only, 4 MiB encoded size,
1920-pixel longest edge, capture request expiry at 30 seconds, and analysis
deadline at 120 seconds. The agent's broker HTTP client timeout is 40 seconds.
No automatic image retry. The broker persists image bytes in private Blobs
with a five-minute expiry; images are not stored in Tables or transcripts.
The capture response includes `X-Capture-Id`. After receiving and validating
the complete JPEG/PNG, the agent acknowledges that capture through the
authenticated, session/command-bound acknowledgement route. Deletion completes
before the client returns the image for model processing. Repeated
acknowledgements are harmless; an unsuccessful acknowledgement fails explicitly.

Stop, End, command completion, and command failure also delete remaining session
images. A hosted cleanup service runs immediately and once per minute thereafter
to delete expired blobs, including upload orphans and images left by crashed
instances. Expiry is stored with the immutable blob, independently of the session
record, so deleting a session does not erase the cleanup information. Expired
images are refused before download and rechecked after download. Storage outages
can delay physical deletion; cleanup failures are logged without image content
and retried at the next sweep. Blob creation is conditional and cannot overwrite
an existing capture.

The agent replies using the incoming Teams turn context. The companion cannot
post messages or images to Teams.

Capture waiters remain process-local. The broker must run as a single instance
until capture coordination is shared and startup recovery no longer resets
sessions active on other instances.

The broker serializes commands and deduplicates Teams activity IDs. Stop and
End fence stale callbacks and pending delivery. A lost outbound channel
acknowledgement is marked uncertain rather than blindly resent.

## Data retention and monitoring

End Session deletes application text/history and removes pairing. Stop Sharing
does not delete the text conversation. Neither operation can recall content
already processed by the model or delete copies retained independently by Teams.

Screenshot bytes are not included in persistent history or logs. Model requests
set `store=False`; this is not a promise about all provider-side retention.
The application does not post screenshots into Teams conversations.
Agent automatic instrumentation is disabled to avoid unexpected payload capture;
application logs contain operation metadata and safe failure categories.
The ephemeral Blob account must not retain deleted copies through soft delete,
versioning, snapshots, or backups. That dedicated cloud account and its identity
permissions are a later deployment increment, not a change to an existing account.

## Increment 1 local verification

The screenshot storage slice has been tested against an isolated Azurite instance:
immutable/private blobs, scope and generation isolation, restart-safe reads,
expiry, acknowledgement deletion, Stop/End/completion/failure deletion, and
cleanup after a simulated deletion outage. Synthetic HTTP testing exercised the
real broker's bind, handoff redemption, sharing, capture, upload, acknowledgement,
and end-session routes. The image bytes matched exactly, anonymous
acknowledgement was rejected, and repeated acknowledgements returned no content.

The agent unit tests cover valid receipt acknowledgements, corrupt or unidentified
responses (no acknowledgement), and failed acknowledgements (no image returned
for model processing). Those storage-slice checks did not require a live model
call, Teams interaction, or cloud deployment.

## Local M365 Agents Playground

`npm run start:playground` builds and starts the app, isolated in-memory Azurite,
and Microsoft 365 Agents Playground. All listeners are loopback-only.
Only model settings are read from private configuration; the launcher generates
ephemeral local service secrets and uses a synthetic bot identity. No Entra or
Teams registration is changed. Azurite data is discarded when the launcher exits.
The launcher refuses occupied ports and shuts down only its own child processes.
Playground telemetry and event recording are disabled; local diagnostic files
are kept in the ignored, owner-only `.azure/playground` directory.

The opt-in `/playground/messages` endpoint requires `SUPPORT_LOCAL=1`,
the Development environment, and `Playground:Enabled=true`. It rejects remote
peers, forwarded requests, external Host values, and external browser origins.
It maps messages to one configured simulated user and personal conversation,
then runs the existing SDK middleware and agent through a request-scoped
`ChannelAdapter`. Replies return inline using Playground's `expectReplies`
delivery mode; the simulated Teams connector URL is never contacted.
Installation/conversation updates are acknowledged without creating commands.
Delegated sign-in is unavailable in this simulation. The production Activity
routes and their authentication and identity validation remain unchanged.

Chrome acceptance verified that a real Playground message renders the sharing
card and its link opens the React companion, which redeems its session cookie
and can read its authenticated session on localhost. A synthetic browser stream
remained local until an explicit analysis request uploaded one frame through
the normal back-channel. The initial model check exposed a deleted endpoint in
private local configuration; it was corrected to the existing model account.
The user then explicitly approved an account-scoped Cognitive Services OpenAI
User assignment for the current CLI identity; ARM readback verified its exact
role, principal, and scope. No model deployment or bot registration was changed.
After propagation, full Chrome acceptance verified one explicitly requested
synthetic screenshot, the live model correctly reading its build reference,
and the answer appearing in both Playground and the companion transcript.
End session then revoked companion access (HTTP 401). The OS screen picker was
replaced only in the test browser with a synthetic canvas stream; real desktop
selection remains a manual check. The agent suite passes 86 tests, and the
launcher checks pass four Python and two Node tests.

```mermaid
flowchart LR
    Playground[M365 Agents Playground: simulated local user] e1@<--> Local[Loopback-only SDK transport]
    Local e2@<--> Agent[Existing support agent]
    Agent <--> Broker[Local broker]
    Companion[React companion on localhost] e3@<--> Broker
    Broker <--> Azurite[Isolated Azurite: Tables and private Blobs]
    Agent e4@<--> Model[Azure model deployment]
    classDef animated stroke-dasharray: 9,5,stroke-dashoffset: 900,animation: dash 30s linear infinite;
    class e1,e2,e3,e4 animated;
```

## Increments 4 & 5: Magentic Bot + Foundry Responses Screen Specialist

The Teams bot (`src/agent/dotnet/`) now orchestrates turns with Microsoft Agent
Framework's bounded Magentic workflow (`AgentWorkflowBuilder.CreateMagenticBuilderWith`
in `Microsoft.Agents.AI.Workflows` `1.28.0`) coordinating `SupportManager`,
`SupportAdvisor`, and `ScreenSpecialist` (`MaxRounds=8`, `MaxStalls=2`,
`MaxResets=1`, `RequirePlanSignoff=false`).

The `ScreenSpecialist` runs as a separate .NET 10 Foundry Hosted Agent service
(`src/screen-agent/dotnet/`) using `Microsoft.Agents.AI.Foundry.Hosting`
(`AddAgentServerCore` / `AddFoundryResponses` / `MapFoundryResponses`) over
Foundry's native `POST /responses` protocol on port `8089` locally. It attaches
`InMemoryChatHistoryProvider` to `ChatClientAgent` and persists sessions via
`FileSystemAgentSessionStore` (`SCREEN_SESSION_STORE_DIR`).

Key boundaries preserved:
- Bot owns capture authorization (`/analyze` or card button) and enforces
  at-most-once capture per turn via `TurnCaptureContext`.
- `ScreenSpecialist` fetches and validates screenshots from the broker,
  acknowledges/deletes the Blob, and returns text-only Responses output so raw
  images never enter the bot's Magentic transcript.
- `ScreenSpecialistClient` chains `previous_response_id` per support session so
  follow-up questions without `/analyze` query the persisted ScreenSpecialist
  conversation without triggering a new screen capture.
- The companion browser capture is restricted to browser tabs (`displaySurface:
  "browser"`, `selfBrowserSurface: "exclude"`, `surfaceSwitching: "exclude"`).

Verified with 91 `SupportAgent.Tests`, 4 `ScreenSpecialist.Tests` (including
auth, header validation, and 2-turn `previous_response_id` image persistence
without recapture), 14 non-Azurite `SupportWeb.Tests`, 4 Python launcher tests,
52 Vitest tests, and a live 2-turn Chrome/Playwright E2E acceptance test against
`gpt-5.4` via M365 Agents Playground (`LOCAL-BUILD-742` on Turn 1 with 1 upload;
`graeme-demo` on Turn 2 with 0 additional uploads).

## Evidence and remaining gates

Implemented local checks cover Activity-only routing and screenshot responses,
broker authorization/session/cancellation logic, and browser
auth/capture/client behavior. The .NET solution build and xUnit suites pass, as
do the React typecheck, production build, and Vitest suites. Release publish
outputs contain the agent executable and the broker with its React `wwwroot`
assets.

A live call to the configured model correctly read a unique code from a synthetic
PNG. The generated conventional app package still requires interactive upload
and real Teams/browser acceptance.
The actual hosted service's identity, connector delivery, runtime
configuration, and real OS screen-picker behavior remain deployment acceptance
gates. No desktop-control capability is implemented.
