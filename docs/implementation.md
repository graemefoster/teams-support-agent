# Implementation

## Built components

The .NET 10 hosted agent uses ASP.NET Core and the Microsoft 365 Agents SDK to
handle Teams activities and channel delivery. The reasoning loop uses the
OpenAI-compatible Azure model API directly; it does not need an additional
orchestration framework for this single-model workflow.

The ASP.NET Core broker authenticates user and service JWTs separately,
maintains owner-bound support sessions in Azure Tables, and relays on-demand
screenshots in memory. The Teams tab keeps its Entra token and mints a single-use
browser handoff. The external React companion exchanges that code for an
`HttpOnly` cookie restricted to one support session, then supplies local video
preview, Start Sharing, Stop, and the mirrored transcript. Messages and analysis
requests originate only in Teams.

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
    classDef animated stroke-dasharray: 9,5,stroke-dashoffset: 900,animation: dash 30s linear infinite;
    class e1,e2,e3,e4,e5 animated;
```

```mermaid
flowchart TD
    Ask[User sends /analyze or clicks the Teams Analyze card] e1@--> Request[Agent opens capture HTTP request]
    Request --> Pending[Broker records pending capture and waits]
    Pending --> Poll[Sharing browser polls session once per second]
    Poll --> Preview[Browser captures a fresh frame]
    Preview e2@--> Memory[Transient frame relay]
    Memory --> Response[Broker returns image in the waiting HTTP response]
    Response e3@--> Vision[Agent sends image input to vision model]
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

The Teams tab and sharing window additionally expose an explicit `Send
screenshot to Teams` action. Either surface can create the request, but the
cookie-authenticated sharing window cannot complete it. The open Teams tab reads
the current `context.chat.id`, supplies a fresh Teams SSO assertion to the
broker, and authorizes the capture. The broker exchanges that assertion through
OAuth on-behalf-of for delegated Microsoft Graph `ChatMessage.Send`, requests
one fresh frame from the sharing window, and posts it with Graph
`hostedContents`. Graph tokens and the Teams assertion remain server-side. The
The agent has no polling worker and is not part of this post path; Teams wakes
it by delivering the resulting message as a normal Activity.

In the observed personal-agent chat, Teams renders the Graph `hostedContents`
image but does not include it in the bot Activity as a conventional image
attachment. To bridge that representation boundary without reintroducing a
worker, the broker keeps the captured bytes in memory for at most two minutes,
keyed by the Graph response message ID. The inbound Teams Activity carries the
same ID; the newly awakened agent claims the matching frame once through its
private authenticated broker channel. The claim deletes the bytes immediately,
and End Session also clears any unclaimed frames.

Inbound Teams PNG/JPEG attachments are also supported. Data URLs are decoded
with strict base64 validation; Connector attachment URLs must use HTTPS, match
the authenticated Teams service host, and match the bounded attachment route.
All bytes then pass through SkiaSharp format, dimensions, and size validation.

App limits: one pending analysis per user, JPEG/PNG only, 4 MiB encoded size,
1920-pixel longest edge, capture request expiry at 30 seconds, and analysis
deadline at 120 seconds. The agent's broker HTTP client timeout is 40 seconds.
No automatic image retry or durable image storage.

The agent replies using the incoming Teams turn context. The companion can
request a screenshot post but cannot authorize Graph or impersonate a Teams
user; the open SSO-authenticated Teams tab must finalize every post.

The broker serializes commands and deduplicates Teams activity IDs. Stop and
End fence stale callbacks and pending delivery. A lost outbound channel
acknowledgement is marked uncertain rather than blindly resent.

## Data retention and monitoring

End Session deletes application text/history and removes pairing. Stop Sharing
does not delete the text conversation. Neither operation can recall content
already processed by the model or delete copies retained independently by Teams.

Screenshot bytes are not included in persistent history or logs. Model requests
set `store=False`; this is not a promise about all provider-side retention.
Screenshots posted by the explicit `Send screenshot to Teams` action are an
intentional exception: the image is included in the Teams conversation and is
therefore subject to Teams/Microsoft 365 retention.
Agent automatic instrumentation is disabled to avoid unexpected payload capture;
application logs contain operation metadata and safe failure categories.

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
