# Plan: local-first support architecture increments

Build and try one increment at a time. Do not provision or deploy cloud
resources as part of implementation. Only real model inference requires Azure;
the application services run locally. Ngrok exposes the traditional bot's
authenticated `/api/messages` endpoint to Azure Bot/Teams and provides an HTTPS
origin for the browser companion. Internal service traffic stays local.
Use Microsoft 365 Agents Playground for the local bot test loop, not the
Foundry playground. Keep the bot's channel authentication and tenant/user/
conversation checks; verify Playground's supported identity setup before
enabling this path.

## Increments

1. [x] Persist validated screenshots in private Blob Storage (Azurite locally).
   Return capture identifiers, acknowledge receipt only after validating the
   complete image, delete acknowledged images, and sweep expired images after
   failures or restarts. Keep the existing Teams flow and single-instance
   broker coordination for this first increment.
2. [x] Add an explicit local-only Microsoft 365 Agents Playground transport,
   keep production authentication unchanged, and provide one local launcher
   for Playground, the agent, broker, and isolated Azurite.
3. [ ] Replace process-local waiters with shared capture state and conditional
   updates. Exercise two brokers against the same Azurite instance, including
   stop/end races, instance restarts, duplicate uploads, and cleanup failures.
   Replace global startup recovery with expiry-based recovery.
4. [x] Host the traditional Teams bot on the local App Service equivalent and
   add a bounded Magentic workflow with support and screen participants.
   Use verified Microsoft Agent Framework APIs, not a bespoke manager loop.
5. [x] Run the screen participant as a separate local HTTP service using the
   same supported native protocol that will be hosted in Foundry. Keep images
   out of the shared orchestration transcript and preserve bot-owned capture
   authorization and Teams delivery fencing.
6. [ ] Add content-free operational telemetry and synthetic marker checks.
   Prompts, responses, tool payloads, and screenshots must not enter operational
   exports. Any content recording is separate and disabled by default.
7. [ ] Update deployment configuration for the proven local architecture,
   including dedicated ephemeral-image storage and workload identities.
   Live Azure/Teams acceptance remains an explicit later step.

## Verification

For each increment run focused .NET 10 tests, the relevant browser/script
checks, and a local integration check where applicable. Keep synthetic test
data isolated from other local services. Record the implemented scope and
remaining limits in `docs/implementation.md`, then stop for the user to try it.

The existing Activity routes and authentication remain unchanged until the
replacement bot/participant contract is verified and implemented. Native
Foundry participant APIs may supersede the old Activity-only design; do not
silently replace those routes during the storage increments.
