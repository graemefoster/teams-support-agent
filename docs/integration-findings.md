# Live integration findings

This is the running record of discoveries from the local Teams support demo.
Record observations separately from explanations or unverified expectations.
Do not include credentials, pairing codes, screenshots, raw Activities, or private
conversation/user identifiers.

## November 27, 2026: Foundry hosted agents, AI Gateway MCP, Agent 365 telemetry, and session growth

- **Foundry Responses hosting (`Microsoft.Agents.AI.Foundry.Hosting` + `Azure.AI.AgentServer.Core`)**:
  - `AddFoundryResponses()` must be called on `WebApplicationBuilder` (`builder.AddFoundryResponses()`), not `builder.Services.AddFoundryResponses()`, so response-storage and task-storage bind the same configuration section.
  - Hosted Responses protocol version must be `2.0.0` in `azure.yaml`.
  - Foundry's Responses gateway strips custom `X-Support-*` HTTP headers; pass capture authorization (`support_session_id`, `support_command_id`, `support_capture_authorized`) in the standard OpenAI Responses `metadata` object instead.
  - Using `WebApplication.CreateBuilder(args)` + `AddAgentServerCore()` (Tier 3 standalone) skips `AddAgentHostTelemetry()` and leaves the container with no OpenTelemetry `TracerProvider` (`ActivitySource.StartActivity(...)` returns `null`, zero spans exported to Agent 365). Switching to `AgentHost.CreateBuilder(args)` + `.ConfigureTracing(...)` enables `Microsoft.OpenTelemetry` in Agent 365-only mode and exports OTLP traces to `agent365.svc.cloud.microsoft` with HTTP 200.
- **Agent 365 tool map & AI Gateway MCP visibility**:
  - On the Foundry account, `a365LoggingEnabled` and `a365Status` are only exposed on newer ARM API versions (e.g., `2026-11-15-preview`).
  - Connecting AI Gateway to Agent 365 assigns `A365 Gateway Policy Operator` on the gateway; switching the MCP server from dynamic to **static** tool discovery allows Agent 365 to see the server without live `tools/list` probing.
  - Deterministic C# calls made *before* the LLM runs (such as pre-LLM `capture_shared_screen` MCP calls) do not emit `execute_tool` spans automatically via `FunctionInvokingChatClient`; emitting explicit `execute_tool` spans on `Experimental.Microsoft.Extensions.AI` surfaces them on the Agent Map.
  - Agent 365 groups tool nodes by `gen_ai.tool.server.name` (alongside `gen_ai.tool.name`, `gen_ai.tool.type`, `server.address`, `url.full`); omitting `gen_ai.tool.server.name` causes calls to render as **"Unknown tool"**.
  - `teams-support-agent` (hosted on `Microsoft.Agents.Hosting.AspNetCore`) does not automatically export to Agent 365 without adding `Microsoft.OpenTelemetry`.
- **Latency, Teams retries, and long-lived sessions**:
  - Running Magentic planning on `/analyze` added ~14s of LLM latency before calling the screen specialist, pushing total cold-start latency past Teams' retry threshold (~23s) and causing duplicate-activity `409 Conflict` errors. Bypassing Magentic on `/analyze`, deduplicating `activity.Id`, and reusing a singleton `McpClient` eliminated both the planning delay and repeated 4-request MCP handshakes.
  - Long-lived Teams chats hit the broker's 40 KB Azure Table Storage entity cap (`413 session_full`) because `Events` and completed `Commands` grew unbounded and real users rarely click **End Session**. The broker now trims `Events` and terminal `Commands` automatically before enforcing `MaxSessionBytes`.

## November 26, 2026: back-channel-only screenshots

- Screenshot posting into Teams, the Graph posted-frame cache, and inbound
  Teams image ingestion have been removed from the source. Earlier observations
  below describe historical behavior, not the current contract.
- Screenshots now use only the existing `/analyze` capture request/response
  back-channel. The companion uploads a requested frame; the agent returns a
  text reply in the original Teams turn.
- This removal does not make the broker scale-out safe: capture waiters remain
  process-local, and startup recovery resets shared sessions. A single broker
  instance is required until distributed capture coordination is implemented.
- These are source changes; no deployment or live Teams acceptance is implied.

## October 2, 2026: screenshot posting from a personal static tab

- The deployed Live session tab did not receive `context.chat.id`. The previous
  screenshot-post flow rejected the request before capture; reopening the tab or
  companion could not fix the missing context.
- The corrected backend resolves the authenticated user's installation of the
  configured manifest app ID, then uses Graph's installed-app `/chat` endpoint.
  The browser supplies only the screenshot request ID, not the destination chat.
- This adds delegated `TeamsAppInstallation.ReadForUser` alongside
  `ChatMessage.Send`; the user explicitly approved the permission, code update,
  and deployment to the existing App Service. Teams SSO remains in the tab;
  no Graph or Teams token is given to the companion.
- Pending authorization requests expire after 60 seconds. Screenshot errors are
  shared with both windows, and Stop Sharing cancels pending screenshot work.
- The fix was deployed to the existing App Service at approximately 07:45 UTC.
  Health and anonymous-access rejection passed; deployed UI and backend files
  match the local build. A real Graph screenshot post still needs an interactive
  retry. Do not infer end-to-end success from these checks or ordinary replies.

## September 29, 2026: architecture correction

- The intended product is a conventional Teams personal app with bot Chat and a
  Live session static tab, not an Agent 365 AI teammate.
- `a365 publish --aiteammate true` created the user-shaped hired instance.
  `a365 publish --aiteammate false` previews the desired non-teammate package,
  but the installed CLI reports that its Phase B publish implementation is not
  available. Adding `--use-blueprint` instead selects registration-only behavior
  and produces no package.
- Teams Developer CLI `teams app create --teams-managed` created the supported
  conventional registration without an Azure Bot resource. The resulting app
  uses one Entra identity for bot messaging and `api://botid-<app-id>` tab/API SSO.
- The final manifest contains a personal bot, the reserved `conversations` Chat
  tab, and the `livesession` static tab. It contains no `agenticUserTemplates`.
- Live diagnostics passed all bot registration, endpoint reachability, manifest,
  and SSO checks. The generated package is `manifest/manifest.zip`; upload and
  end-to-end UI acceptance remain interactive.

## September 27, 2026: current evidence

| Area | Confirmed observation | Implication |
| --- | --- | --- |
| Teams chat | The hired instance replied to a real `hello` message. | The local authenticated Activity host, model call, and Teams reply path work for ordinary text. |
| Sharing card | `/share` delivered our Adaptive Card in Teams. | Card delivery and the companion link work. |
| Companion | The broker reported the session paired and sharing. | Browser sign-in, owner-bound pairing, and starting sharing succeeded. |
| Screen analysis | The Analyze button was rejected before screenshot capture. | End-to-end live screenshot analysis is not yet proven. |
| Chat metadata | The saved normal-message reference was `personal`; the Analyze callback was `groupChat`. Both had exactly the same conversation ID. | Do not assume the conversation-type label is identical across delivery paths. This does not prove there are additional chat participants. |
| Callback identity | The rejected callback had channel `msteams` and a sender Entra object ID. | The displayed signed-in/personal-chat error was misleading: the failing predicate was the conversation-type check, not a missing user ID. |

### Analyze callback correction

`validate_channel` originally required `conversationType == personal` on every
message. The real card callback failed that predicate.

New cards carry the opaque support-session ID as a lookup selector, not as an
authorization credential. The agent validates channel identity, tenant, sender,
and connector before reading the server-held session. It accepts a card labelled
`groupChat` only if that session belongs to the same tenant/user and contains the
same previously validated personal conversation ID.

The authoritative personal reference is preserved rather than overwritten with
the callback's `groupChat` metadata. The broker checks the expected session and
unchanged reference again while serializing command creation, so an ended,
replaced, or rebound session cannot be used between lookup and enqueue.

Actual group chats, unrelated conversations, other users/tenants, missing user
identity, and untrusted connector endpoints remain rejected. Older cards lack
the new session binding: send `/share` for a fresh card after updating the agent.
Restarting the broker deliberately stops sharing; start sharing again afterward.

Status: correction implemented; live retry still required.

## Registration, publication, and hiring are different steps

- Creating an Entra agent identity blueprint does not publish an M365 app.
- Registering its messaging endpoint tells the platform where to route messages;
  it does not upload the app package.
- The installed `a365 publish --aiteammate true` command generated
  `manifest/manifest.zip` for manual upload. Its success did not mean an upload
  had happened.
- That ZIP uses `agenticUserTemplates` and `activityProtocol`. It publishes a
  template from which an agent-user instance is created/hired, not a universally
  available conventional Teams bot.
- The AI-teammate/hiring path was initially accepted while its UX implications
  were unclear; it was superseded on September 29 by the conventional app design.
- With the installed CLI, `publish --aiteammate false --use-blueprint` returns
  without producing a package and directs registration through setup. That is
  not proof of a non-hiring Teams messaging path without a bot registration.
- No Azure Bot Service resource was created for this local integration.

Evidence: actual CLI output and `PublishCommand.cs` at the installed CLI commit
`ea1579f37f`; actual generated ZIP; user-confirmed hired-instance chat.

## Identity and local configuration

- On September 29, 2026, deleting the app in Teams Admin Center removed the
  Teams developer app and Teams-managed bot routing, but a hidden Microsoft 365
  Agent Registry record continued reserving the old app ID. Because the record
  was not visible in Registry or Requests, recovery used a new Teams-managed
  app/bot ID while retaining the
  existing tab/API app identity.
- Teams CLI diagnostics assume `webApplicationInfo` uses the bot app identity.
  Their bot-app SSO failures are not applicable to this split-identity design;
  the separate API app owns the domain-bound identifier URI, `access_as_user`
  scope, Teams desktop/web preauthorization, and SPA redirect.
- Teams client preauthorization does not itself grant tenant consent. The
  `access_as_user` delegated scope required explicit admin consent before the
  newly uploaded app could complete embedded-tab SSO.
- TeamsJS SSO cannot operate after `openLink` launches an ordinary browser
  context. Instead, the authenticated tab or agent creates a five-minute,
  single-use code in the URL fragment. The browser redeems it for a signed,
  `HttpOnly` cookie bound to the same tenant, user, and exact support session.
  The Teams JWT never leaves the embedded tab.
- The first live `/analyze` after handoff timed out because capture explicitly
  rejected `document.visibilityState !== "visible"`. Returning to Teams to send
  the command necessarily backgrounded the sharing browser. Capture now reads a
  still directly from the active display `MediaStreamTrack`; foreground
  visibility is no longer required after the user explicitly starts sharing.
- The `Send screenshot to Teams` button is available in both the
  SSO-authenticated Teams tab and the cookie-authenticated sharing window. The
  latter can only queue a request. The open Teams tab must supply its fresh SSO
  assertion and current chat ID; the broker then uses OAuth on-behalf-of and
  delegated Graph `ChatMessage.Send` to post one captured image as the signed-in
  user. No Teams or Graph token is transferred to the sharing window.
- The earlier agent-worker/proactive implementation was removed. The Python
  process no longer polls the broker for browser-origin commands and is not
  required to be warm for the screenshot post. The agent wakes through normal
  Teams Activity delivery when the Graph message reaches the conversation.
- Teams rendered the Graph-hosted image but delivered the corresponding bot
  Activity without a standard `image/jpeg` attachment URL. The Graph response
  message ID matched the Teams Activity ID, so the broker now holds the already
  captured bytes in memory for up to two minutes under that ID. The Teams-woken
  agent claims the frame once; there is still no polling worker or durable
  application screenshot archive.
- The SDK's authenticated aiohttp host is used for local ingress. Direct
  unauthenticated POSTs to the public messaging route returned 401.
- Agent-to-broker calls stay on loopback and use a private local service token.
  That token does not authorize browser APIs.
- The Agent 365 CLI's standard setup requested broad Graph scopes. The user
  explicitly approved them; this was not a narrowly scoped permission profile.
- The messaging-permissions command also requested observability and Power
  Platform permissions. Our support code does not itself call Power Platform.
- A browser error after consent did not mean consent failed: raw Graph
  `oauth2PermissionGrants` showed the expected delegated grant. The CLI scope
  summary did not reflect that grant accurately.
- Later CLI commands were observed to remove the credential field from generated
  configuration. `.env.local` holds the working runtime configuration and must
  not be overwritten from incomplete generated state. Do not recreate a
  blueprint merely because a local generated field is missing.
- The CLI reported plaintext credential storage on macOS. Credential-containing
  local files are ignored and restricted to mode 600.

## Hosting and screen relay

- Both public entry points use one Dev Tunnel with separate ports: the Python
  Activity host on 8088 and the broker/companion on 3000. The assigned tunnel
  hostname is not derived directly from the friendly tunnel name.
- Both applications run locally; no replacement of the existing Azure App
  Service application was performed.
- Local processes and tunnel hosting are attached to the CLI session.
- Teams is the only place to initiate agent work. There is no Invocations
  endpoint, browser message composer, or browser Analyze button.
- The browser polls `/api/session` for a pending capture. The agent's single
  HTTP capture request waits for the browser's fresh image upload and receives
  image bytes in its response. There is no WebSocket or SignalR layer.
- The application does not archive screenshots. Application text/session state
  is stored in the local Table Storage emulator; provider and Teams retention
  remain separate.
- A broker restart invalidates pending work and stops sharing. Stop Sharing
  cancels capture but retains the transcript; End Session deletes app-owned
  session state. Neither operation deletes Teams or provider histories.

## Validation lessons

- A package existing on disk, passing schema validation, being uploaded,
  being approved, and successfully handling Teams messages are distinct gates.
- Python's JSON Schema schema-self-check rejected a JavaScript Unicode regex
  in Microsoft's official schema. Validating the actual app manifest against
  that schema succeeded. Do not confuse a validator compatibility issue with
  an invalid app manifest.
- Initial logs only reported `ValueError`, concealing the failing identity
  predicate. Rejection logs now record the reason, bounded channel/type labels,
  and presence flags, not raw Activities or user content.
- Automated screenshot relay tests and a successful synthetic model-image call
  do not establish that a real Teams/browser capture round trip works. Record
  the actual live result separately when it is observed.
