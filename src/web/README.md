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

## Authentication and session flow

App Service Easy Auth signs the user in and sets a same-origin session cookie; the
SPA has no MSAL, Teams SDK, pairing code, or `/api/config` dependency. Every API
call is a same-origin `fetch` with `credentials: "same-origin"`, `cache: "no-store"`
and `X-Requested-With: XMLHttpRequest`. Easy Auth answers an unauthenticated XHR with
401 or an empty-body 403; either shows a Sign in link to
`/.auth/login/aad?post_login_redirect_uri=/`. The page and broker use
`Referrer-Policy: same-origin`: Easy Auth rejects cookie-authenticated POSTs without a
same-site `Referer` as cross-site request forgery (403.60).

The page loads `GET /api/session` once. A 404 means the user has no support session
yet: send `/share` to the bot in Teams, then refresh. While the session is live the
page long-polls `GET /api/capture-request?generation={n}&sharing={bool}` with
the last-seen state (200 at once on a pending capture or a difference, otherwise
204 after up to 30 seconds), re-issuing it immediately and backing off for a few seconds after network
errors. A response begun before a local sharing change is discarded and replaced
by a fresh `/api/session` snapshot. When a capture is pending for the generation
this window shares, the page captures and uploads one frame. There is no transcript;
the conversation stays in Teams.

Source layout: `App.tsx` composes `useSupportSession` (session load and long poll,
via `sessionWatcher.ts`), `useSharing` (local media, extension sharing, generation
fencing, serialized sharing mutations), `useCaptureRequests` (answers each capture
request once, via `captureUpload.ts`), and the presentational `SharingControls`,
`CapturePreview`, and `SessionNotices` components.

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
  screen selection, upload, and network outages.
- Mutations are serialized so Stop/End cannot be overtaken by an in-flight Start.
  Long-poll responses begun before a mutation are discarded.
- Reload never starts capture or writes sharing=false. Starting to share is always
  allowed and takes over from any other window; only an explicit Stop or the local
  track-ended event revokes broker sharing. A server-generation change stops the old
  local stream without revoking the new owner.
- Unmount/pagehide stop local tracks and abort work. Browser teardown cannot
  guarantee a network acknowledgement; pending server requests must expire.
- Stop cannot recall content already submitted to the model. End deletes the
  support session through the broker, not Teams/provider history.

## Validation and remaining integration checks

Focused Vitest tests cover dimensions, freshness, timeout, cancellation, late
encoding, image-size limits, cookie transport with the anti-forgery header, the
sign-in and no-session states, the capture-request long poll, and sanitized API
errors. Real Easy Auth sign-in, OS screen-picker permissions,
capture after minimizing/suspending, and end-to-end model delivery need a configured
broker and manual Edge/Chrome testing on Windows/macOS. An unchanged or background
screen that produces no new frame fails visibly instead of returning an old image.
The long poll carries session metadata only; frames are uploaded only on request.
