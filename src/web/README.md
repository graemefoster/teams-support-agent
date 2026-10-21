# Support companion UI

React + TypeScript + Vite workspace. Use Node.js 24 LTS for the supported tooling
baseline (Vitest 5 excludes the end-of-life Node.js 23 line).
Run the repository's coordinated `npm install`,
then `npm run dev --workspace @teams-support/web`. Vite proxies `/api` to the broker
at `127.0.0.1:3000`, matching the broker's local default. For a different broker
address, set `BROKER_ORIGIN` when starting Vite. Production
serves `dist` from the same public origin as the API and does not use this proxy.

```sh
npm run typecheck --workspace @teams-support/web
npm run test --workspace @teams-support/web
npm run build --workspace @teams-support/web
```

## App Service code deployment

The UI and broker share one existing Azure App Service through code/ZIP deployment;
no Docker image, Container Apps, or ACR is required. The .NET web project's
MSBuild targets run the Vite production build and publish `src/web/dist` into
ASP.NET Core's `wwwroot`. Start `SupportWeb.dll`, not the Vite development
server. Coordinate restore, build, test, and deployment from the repository root.

Set the broker's `PUBLIC_URL` to the final public HTTPS origin and register that
origin followed by `/` as an Entra SPA redirect URI. The UI derives its redirect
URI from the current origin, so changing the App Service hostname requires no
frontend source changes. Configuration remains supplied by `/api/config`.

The broker supplies public `tenantId`, `clientId`, and delegated `scope` configuration
at `/api/config`. Register the public origin followed by `/` as an Entra **SPA**
redirect URI. Authentication uses MSAL Browser 4, authorization code + PKCE,
session-storage caching, and bearer headers. Initial interactive sign-in and
re-consent require a button click; background API calls never launch sign-in.
Redirect sign-in is available only in the standalone browser.

The Teams SDK loads and initializes only inside an iframe. Host initialization is
best effort; standalone capture never depends on Teams. Popup policy and
third-party storage restrictions can prevent embedded sign-in; open the browser
companion in that case. MSAL 5 is intentionally not selected: its redirect-bridge
BroadcastChannel popup transport has cross-origin iframe storage-partition limits.
Updating it requires an explicit embedded-auth strategy and a bundled bridge page.

The pairing link contains only an opaque reference, not credentials. A successful
pairing removes `pair` from the address bar. A redirect temporarily keeps that
reference in session storage. An already-consumed reference does not bypass pairing;
the authenticated user's existing session can still be retrieved from `/api/session`.
The Teams tab can open the same public origin in the standalone browser.

## Capture safety

- Screen selection occurs only in a direct Start sharing gesture, with no audio.
- The live `<video>` is local preview, not a video upload. Only broker-requested
  frames are encoded, at most once per capture ID/generation in this page.
- Capture requires a live track, a visible document, valid video dimensions, and
  a fresh `requestVideoFrameCallback` within 2.5 seconds. No stale-frame fallback.
- Images are resized to a longest edge of 1920, encoded as JPEG, and bounded to
  4 MiB. The canvas is cleared after encoding. No object URLs, logs, or local
  screenshot archive are created.
- Stop immediately stops tracks, detaches preview, invalidates local work, and
  aborts uploads before posting sharing=false. Stop remains available during
  sign-in failure, screen selection, upload, and network outages.
- Mutations are serialized so Stop/End cannot be overtaken by an in-flight Start.
  Poll responses begun before a mutation are discarded.
- Reload never starts capture or writes sharing=false. Another browser may own
  the sharing session; only an explicit Stop or the local track-ended event revokes
  broker sharing. A server-generation change stops the old local stream without
  revoking the new owner.
- Unmount/pagehide stop local tracks and abort work. Browser teardown cannot
  guarantee a network acknowledgement; pending server requests must expire.
- Stop cannot recall content already submitted to the model. End deletes the
  app-owned transcript through the broker, not Teams/provider history.

## Validation and remaining integration checks

Focused Vitest tests cover dimensions, freshness, timeout, cancellation, late
encoding, image-size limits, bearer transport, and sanitized API errors.
Real Entra sign-in, Teams desktop/web host behavior, OS screen-picker permissions,
capture after minimizing/suspending, and end-to-end model delivery need a configured
broker and manual Edge/Chrome testing on Windows/macOS. An unchanged or background
screen that produces no new frame fails visibly instead of returning an old image.
The live transcript polls every second; polling carries text/session metadata only.
