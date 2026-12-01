# Design option: proactive screen watching

**Status: not built.** This option was raised for discussion. Today the assistant looks at the
user's screen only when they ask (`/analyze`, the **Analyze** button or "analyze my screen"; see
F5 and F7 in [Architecture](architecture.md#flows)).

## The idea

While the user is sharing, the assistant watches for meaningful changes to the screen and messages
them in Teams without being asked. For example: "That error says your VPN certificate has expired.
Here's how to renew it."

## User experience

1. The user turns on **Watch my screen** in the companion, or sends `/watch` in Teams. This is a
   separate, explicit opt-in on top of sharing.
2. The companion clearly shows that watching is on and when it ends. Watching stops automatically
   after a fixed period (for example 15 minutes), and immediately on **Stop watching**,
   **Stop sharing** or closing the companion.
3. When the screen changes meaningfully, the assistant looks at it. It posts in the Teams chat only
   if it has something useful to say; otherwise it stays silent.

## How it works

```
Companion ── every 10 s: compare screen locally ──► changed enough?
    │ yes (at most once per 30 s)
    ▼
Broker  POST /api/screen-changed  ──► creates an analyze command (origin = watch)
    │                                 and puts a message on a queue
    ▼
Orchestrator background worker reads the queue
    │  claims the command, calls the specialist (F5)
    ▼
Specialist captures a fresh screenshot through the existing path (F7, F10)
    │  decides whether anything is worth telling the user
    ▼
Orchestrator posts a proactive message in the user's Teams chat (F3), or nothing
```

### 1. Change detection in the companion

- Every 10 seconds the companion takes a local snapshot. With browser screen share it already has
  the video stream. With the extension it would ask the extension for a capture, using the same
  mechanism as today.
- It compares a small downscaled greyscale copy (for example 64 × 36) with the last snapshot that
  triggered an analysis. If more than about **5%** of it has changed, the screen counts as changed.
  A low threshold is deliberate: a new error dialog changes only part of the screen, and
  downscaling hides cursor movement and minor noise.
- A trigger fires at most once every 30 seconds, so a scrolling page or a video does not trigger
  continuously.
- Snapshots used for comparison stay in the browser's memory and are never uploaded.

### 2. Send a signal, not the screenshot

The companion sends only "screen changed" to the broker. The specialist then takes the screenshot
through the existing capture path. This keeps today's rule that **a screenshot is only ever taken
because a command asked for it**. All F7 checks still apply: the command is running, sharing is on
and no other capture is pending. No new upload route, and no new stored data.

### 3. A queue between the broker and the orchestrator

The broker writes one message to a queue; a background service inside the orchestrator reads it.

- The orchestrator gets **no new inbound endpoint**; it only reads from the queue.
- Retries and restarts are handled by the queue. Each message is tied to one broker command, which
  the orchestrator must claim, so a message delivered twice is processed once.
- The existing delivery fence drops a result if its command is no longer running or a newer capture
  has happened. Stopping watching would cancel any open watch commands so the fence applies.

An Azure Function would also work, but it adds a component to deploy and secure for no benefit
here.

## Security and consent changes

| Area | Today | With watching |
| --- | --- | --- |
| When a capture is allowed (F5, F7) | The user explicitly asked in this turn | The user explicitly asked, **or** the session has an unexpired watch the user started |
| Consent | Start sharing, then ask | Start sharing, then separately turn on watching, which has a visible indicator and a time limit |
| Broker `/api` (F10) | Session, sharing, capture requests and uploads | Adds "screen changed" and watch on/off, with the same user and own-session checks |
| Messages to Teams (F3) | Replies to the user | Also proactive messages to the same personal chat, only for the session owner |
| New flows | – | Broker → queue (send only) and orchestrator → queue (read only), each with its own managed identity and the narrowest queue role |

The watch flag and expiry are stored on the broker session and enforced by the broker, not by the
companion or the AI.

## Cost and limits

- At worst one analysis every 30 seconds per watching user. In practice far fewer, because
  unchanged screens trigger nothing.
- The "is anything worth saying?" check can use a cheaper model than the full answer.
- Each check should start from a short summary of the session rather than an ever-growing
  specialist conversation.
- Proactive messages are only sent when the specialist finds something worth telling the user,
  which keeps the chat readable and well within Teams rate limits.

## Open questions

- **Networking.** The storage account has public network access disabled, and only the broker
  reaches it, through VNet integration and a private endpoint set up outside this repo's Bicep (see
  [Architecture](architecture.md#not-managed-by-this-repos-bicep)). The orchestrator would need the
  same VNet integration plus a queue private endpoint, or the queue would need to live elsewhere.
- **Defaults.** The capture interval, change threshold, minimum gap and watch duration need tuning
  with real users.
- **Extension banner.** The extension captures through the browser's debugger API, which shows a
  "started debugging this browser" banner on each capture. With a capture every 10 seconds, that
  banner would keep reappearing. Browser screen share avoids this.
- **Noise.** What the specialist should treat as worth interrupting the user for.
