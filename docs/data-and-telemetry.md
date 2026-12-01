# Where data is persisted

Every place this solution stores data, what goes there, how long it stays and who can reach it.
Deployed environment: resource group `rg-teams-support` (Australia East).

## Server side

| Store | What | Retention | Access / network |
| --- | --- | --- | --- |
| **Azure Table** `SupportSessions` (storage account in `rg-teams-support`) | One row per support session: tenant id, user id, status, sharing flag, Teams conversation reference, transcript events (role, text, timestamp), Teams commands (text, status, delivery), pending capture id, last screen-specialist response id (`SpecialistResponseId`, so any orchestrator instance continues the specialist conversation). Owner index row keyed by SHA-256 of `tenant:user`. | Until the user ends the session (`EndAsync` deletes the row). Compacted to the last 40 events/commands; hard cap 40 KB per row. | Broker managed identity only (shared keys disabled, `publicNetworkAccess: Disabled`, private endpoint `pe-storage-table`). Microsoft-managed encryption at rest. |
| **Azure Blob** container `support-screenshots` (same account) | Screenshot PNG/JPEG, optional full-page overview and captured page text for one capture. | `Screenshots:Retention` = **5 minutes** (validated ≤ 5 min). Deleted after the specialist fetches it, and a sweeper runs every minute. | Broker managed identity only, private endpoint `pe-storage-blob`. |
| **Broker memory** | In-flight capture waits (30 s), companion long-poll signals. | Process lifetime. | n/a |
| **Orchestrator memory** (`ScreenConversationStore`) | The specialist `previous_response_id` for the turn in progress, loaded from the broker when a command is claimed and written back on complete. | One turn. | n/a |
| **Foundry hosted agent – Responses storage and session state store** (`AddFoundryResponses`, Foundry project in `teams-support-ai-*`) | Specialist conversation so `previous_response_id` works: the orchestrator's request text and the specialist's answer. **Screenshots and captured page text are not persisted**: they are added to the model call for the capture turn only, and a chat-history storage filter (`ScreenSpecialistAgent.RemoveCapturedContent`) replaces them with a placeholder before the agent session (`agent-framework/sessions`) is saved. Follow-ups answer from the specialist's written observations; anything it did not write down needs a fresh `/analyze`. Chains created before this change still hold images. To verify after deploy: read a new response chain and session state and confirm no image items. | Foundry-managed; **no TTL**. Not deleted by **End session**. | Readable only by the identity that created the response (the orchestrator MI) via Foundry project RBAC; Entra only (`disableLocalAuth`). |
| **Specialist memory** (`InMemoryChatHistoryProvider`) | Chat history per agent session (text only; screenshots removed before storage), rehydrated from the Foundry state store. Optional `SessionStoreDirectory` file store is **not** configured in Azure. | Container lifetime. | n/a |
| **Azure OpenAI** (chat model, `gpt-5.4` today, via the Foundry account) | Prompts/images per call. Stored completions are **off** (`store=false` / `AsIChatClientWithStoredOutputDisabled`). | Not stored by us; standard Azure OpenAI abuse-monitoring retention applies unless exempted. | Managed identity. |
| **Teams / Bot Service** (`F0` bot) | Chat messages in Teams (Microsoft 365 retention policies). Azure Bot is only a registration (bot ID, messaging endpoint); it neither relays nor stores messages. | Per tenant M365 policy. | Tenant users. |

## Telemetry

| Store | What | Retention | Access |
| --- | --- | --- | --- |
| **Application Insights** `appi-teams-support-ekcvivyyuneaq` → Log Analytics `log-teams-support-ekcvivyyuneaq` | Requests, dependencies, exceptions and `ILogger` traces from the broker (`teams-support-ekcvivyyuneaq`), orchestrator (`teams-support-orch-ekcvivyyuneaq`) and screen specialist (Foundry hosted agent). Logs carry session/command/capture ids, status codes, sizes, timings and error messages. The broker and orchestrator do not log user message text or screenshots. The **specialist captures gen-AI message content** (`OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT=true` in `azure.yaml`), so its spans include prompts, page text and responses, and potentially image payloads for the capture turn. Accepted: gen-AI prompt/response content is segregated behind a separate RBAC permission. Health probes, the companion's `GET /api/session` reads and its `GET /api/capture-request` long poll (and their Table reads) are filtered out. The specialist's traces come from the Foundry project's App Insights connection (`infra/foundry-appinsights.bicep`, auth type *Project managed identity*); the hosted agent has no `APPLICATIONINSIGHTS_*` settings of its own. An optional AI Gateway (APIM) in front of the broker logs to its own App Insights; the current environment's gateway uses `appi-ai-genius` in resource group `publicfoundry`. | 30 days; 0.5 GB/day cap on both workspace and component. | Entra ingestion only (`DisableLocalAuth`); the broker and orchestrator identities, the Foundry project identity and the specialist's agent identity each have *Monitoring Metrics Publisher* on the component ([Foundry docs](https://learn.microsoft.com/azure/foundry/observability/how-to/trace-ingestion-entra-authentication)). Read via Azure RBAC. |
| **Agent 365 observability** | Hosted-agent platform traces exported by `Azure.AI.AgentServer`. The export runs only when the agent is hosted and the environment variable `FOUNDRY_AGENT365_TRACING_ENABLED` is `"true"` (`Azure.AI.AgentServer.Core` `FoundryEnvironment.IsAgent365TracingEnabled`). This repo does not set it. If you don't use Agent 365, switch the export off by adding `FOUNDRY_AGENT365_TRACING_ENABLED: "false"` to the specialist's `env` in `azure.yaml`. Not yet tested live: confirm that this value overrides anything the platform sets. | Microsoft-managed. | Foundry/Agent 365 admins. |
| **App Service logs** (`az webapp log tail`) | Container stdout. | Short rolling buffer. | Web app contributors. |

## Client side (user's browser)

| Store | What | Lifetime |
| --- | --- | --- |
| App Service Easy Auth session cookie (`AppServiceAuthSession`) | Encrypted Easy Auth sign-in session for the broker host; the broker reads the user from `X-MS-CLIENT-PRINCIPAL`. | Easy Auth session lifetime. |
| Extension `chrome.storage.local` `trustedOrigin` | Origin of the connected companion. | Until the extension is removed. |
| Extension `chrome.storage.session` `companion`, `target` | Bound companion tab and the chosen shared tab (id, URL). | Browser session; cleared when the companion reloads. |

App Service Easy Auth token store is disabled.
