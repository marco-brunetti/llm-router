# In-page router assistant

The dashboard includes a floating **Assistant** button in the lower-right corner of every page
(`Shared/_Layout.cshtml`, `wwwroot/js/assistant.js`, `wwwroot/css/assistant.css`). It answers
questions about live router configuration and, in Read + write mode, proposes configuration
changes that the user must explicitly approve.

## Controls

- **Model**
  - `Local gateway models` — chat-capable presets from the router DB, with running/loading/
    available state. Defaults to the currently running local model. Selecting a stopped/different
    preset first asks for confirmation because it will cold-start or swap the model on the 8 GB
    4070 node (may interrupt/evict the active model). Tool calls go through the normal gateway
    `/v1/chat/completions` path (loopback).
  - `OpenCode API` — optional adapter for the local OpenCode v2 server (`opencode serve --service`,
    default `http://127.0.0.1:49374`). **Read only**: it runs a restricted `plan` session with
    shell/file/edit/read/web tools denied and injects the router snapshot as untrusted context.
    The picker lists enabled OpenCode models from `/api/model` grouped by provider — including
    **OpenCode Go (subscription)** (`opencode-go`) and OpenCode (free/default) models, excluding
    the duplicate `local` provider entries. Choosing a model sends `{providerID, id}` on session
    creation (`POST /api/session`), so `opencode-go` selections use the user's OpenCode Go
    subscription through OpenCode's own auth (no API key is stored in the router). The OpenCode
    default from `/api/model/default` is marked `default`; switching OpenCode models starts a new
    conversation/OpenCode session (the old session is deleted best-effort) and defaults to the
    OpenCode default when no model is selected. If a model is unavailable, the endpoint returns
    `opencode_model_unavailable`.
    If OpenCode's configured provider is not `local`, the UI shows a cloud data-egress warning
    (router snapshot leaves this machine). The OpenCode API password is read server-side from
    `~/.config/opencode/service.json` (mode 600) or `Assistant:OpenCodeServiceFile` /
    `LR_ASSISTANT_OPENCODE_PASSWORD` / `Assistant:OpenCodePassword`; it is never returned to the
    browser. Start/stop/restart/reset clean up OpenCode sessions through the service API.
    Because OpenCode has no router tools, source questions automatically get a bounded server-side
    source retrieval context (matching lines + snippets from the scoped roots, extracted from the
    question terms) injected with the snapshot; it is read-only and labelled untrusted data.
- **Access mode**
  - `Read only` (default) — read tools only.
  - `Read + write` — requires `Assistant:AllowReadWrite=true` and local admin unlock when
    `Assistant:RequireAdminForWrite=true`. Unlock uses the same local admin token file as Guided
    Development (`<db>.guided-admin.token`, mode 600; print with
    `python3 scripts/guided.py admin-token`), sets an HttpOnly+SameSite=Strict HMAC cookie
    (`lr_assistant_admin`, 8 h), and can be locked from the widget. OpenCode API remains read-only.

## Write tools and approval flow (v1)

Write tools never execute straight from a model response. Each call is validated server-side,
turned into a pending action (random ID, exact args hash, expiry — default 120 s, minimum 30 s),
shown as an **Approve / Cancel** card, and only executed after a separate authenticated POST with
re-checked mode/state/expiry. Stale/expired/duplicate/tampered approvals are rejected.

Write v1 allowlist:

- `start_server` (optional preset), `stop_server`, `restart_server` (optional preset; live swap if
  running), `switch_active_preset`, `enable_server`, `disable_server` (optional stop/drain and
  reason), and `update_preset_fields` (allowlisted fields: `contextSize`, `temperature`, `topP`,
  `topK`, `minP`, `repeatPenalty`, `priority`, `memoryEstimateMb`, `idleUnloadMinutes`,
  `keepLoaded`, `admissionClass`). Deletes, shell, SQL, arbitrary filesystem/edit, secrets, API
  keys, agent handoff are not exposed.

Read tools: `get_router_overview`, `list_servers`, `get_server`, `list_presets`, `get_preset`,
`list_models`, `list_agents`, `get_settings`, `get_recent_errors`, `get_stats`,
`get_benchmarks_summary`, `get_help`, plus read-only source/docs tools:
- `search_source` — literal (case-insensitive default) or .NET regex search across configured
  source roots, with optional virtual subpath filter, max 50 matches, scanned-file/result caps,
  1 s regex timeout, bounded previews.
- `read_source_file` — bounded numbered line range (default 80, max 200 lines, 512 KB file cap,
  binary rejected) from a virtual path like `llm-router/LR.Application/Program.cs`.
- `find_source_files` — filename substring listing with optional virtual subpath.
Source roots auto-detect the nested router repo (`LR.slnx` upward from the app/cwd) and its
parent `ai-balancer` repo (when `AGENTS.md` + `scripts/` exist), or are explicitly configured via
`Assistant:SourceRoots` (`;`-separated absolute/relative paths, optional `label=path`). Traversal
(`..`, absolute paths, colon drives), symlinks/reparse points, nested `.git` repos, `bin/obj`,
`node_modules`, `.venv`, `wwwroot/lib`, and non-allowlisted extensions are rejected/skipped.
Local models call these tools interactively; OpenCode API gets bounded source excerpts instead.

Every write proposal/decision/execution writes an append-only `AssistantAuditEvents` row (tool,
target, redacted summary, args SHA-256, outcome, duration, remote IP) via migration
`20270102052918_AddAssistantAuditEvent`. Secrets/tokens/passwords and prompt content are never
stored in the audit row. Conversation state is in-memory (4 h idle prune, max 200 conversations);
**Clear chat** posts `/api/assistant/reset` and deletes any OpenCode session.

## Security boundary

- Endpoints live only on the admin listener (`/api/assistant/*`, mapped in
  `Pages/Api/AssistantEndpoints.cs`). `/api/assistant` is intentionally not in
  `IsRoutingApiPath`, so the split routing port returns 404 for it (verified).
- Every POST requires Host validation (loopback/local interface/machine name or
  `Assistant:AllowedHosts`), same-origin check when `Origin` is present, and ASP.NET Core
  antiforgery validation (`RequestVerificationToken` from the layout's hidden form).
- Write mode additionally requires `AssistantAdminAuth` when `Assistant:RequireAdminForWrite=true`.
  `RequireAdminForWrite` should remain true until dashboard auth (hardening WP01) lands.
- The model snapshot and tool results are treated as untrusted data; secrets are allowlist-excluded
  from snapshot/tools/config responses; tool output is redacted with the shared redactor and
  truncated. Internal gateway calls set `"user":"router-assistant"` and
  `X-LR-Assistant-Internal: 1`. OpenAiHandler trusts that header only from loopback peers and
  excludes those requests from `ApiRequestLogs`, `ModelStatistics` and `ApiKeyUsageHourly` so
  assistant traffic does not skew user usage stats; execution, routing, queueing and streaming
  are unchanged, and non-loopback clients sending the header are logged/statted normally.
- Read-only local chat works with the dashboard's existing LAN trust boundary; write mode requires
  the admin unlock.

## Configuration (`appsettings.json` → `Assistant`)

```json
"Assistant": {
  "Enabled": true,
  "AllowReadWrite": true,
  "RequireAdminForWrite": true,
  "LocalGatewayBaseUrl": "",
  "LocalGatewayApiKey": "",
  "OpenCodeBaseUrl": "http://127.0.0.1:49374",
  "OpenCodeServiceFile": "~/.config/opencode/service.json",
  "OpenCodeAgent": "plan",
  "OpenCodeModel": "",
  "MaxInputChars": 8000,
  "MaxToolCallsPerTurn": 8,
  "MaxToolResultChars": 6000,
  "MaxHistoryMessages": 40,
  "MaxContextChars": 14000,
  "TurnTimeoutSeconds": 600,
  "ApprovalExpirySeconds": 120,
  "AllowedHosts": "",
  "ToolCapableModels": "",
  "SourceRoots": ""
}
```

- `SourceRoots` blank auto-detects `llm-router` and its parent `ai-balancer` repo; set e.g.
  `"llm-router=/mnt/nasdata/repositories/personal-projects/ai-balancer/llm-router;repo=/mnt/nasdata/repositories/personal-projects/ai-balancer"`
  to explicitly control roots (also editable on **Settings → Router Assistant**; changes reload
  via `IOptionsMonitor` without restart). Source tools are read-only and never write files.

- `LocalGatewayBaseUrl` blank derives `http://127.0.0.1:<Gateway:RoutingPort or Gateway:Port>`.
  If `Gateway:RequireApiKey` is enabled, set `Assistant:LocalGatewayApiKey` (or add loopback auth)
  or local assistant calls will receive HTTP 401.
- The OpenCode service currently binds `0.0.0.0:49374` in this environment; recommend
  `opencode service set hostname 127.0.0.1` as a separate hardening action.

## Endpoints

- `GET /api/assistant/config` — feature/config, model list (local presets with running/available/
  tool-capable flags + OpenCode health/model/provider/cloud warning, `defaultProvider`/`defaultModel`
  and `models: [{provider, model, name, status, isDefault, context, output}]`), write authorization
  state. POST chat/approve `model` object for OpenCode accepts `openCodeProvider` + `openCodeModel`.
- `POST /api/assistant/chat` — streamed NDJSON events: `meta`, `delta`, `tool_result`,
  `approval_requested`, `error`, `done` (awaiting approval ends with `done.awaitingApproval=true`).
- `POST /api/assistant/approve` — `{conversationId, actionId, approve, mode}`; streams
  `approval_resolved`, `tool_result`, then model continuation deltas / further approvals / `done`.
- `POST /api/assistant/reset` — clears conversation and deletes its OpenCode session.
- `POST /api/assistant/unlock` / `POST /api/assistant/lock` — local admin token cookie unlock/lock.

## Tests

- Unit tests in `LR.Core.Tests/Services/AssistantTests.cs`: tool registry read/write filtering and
  schemas, action store hash/expiry/pending semantics, conversation store, admin HMAC cookie/token
  roundtrip. Full suite: `dotnet test LR.slnx -c Release --no-restore`.
- Manual scratch-router smoke: Host/Origin/CSRF guards, split-port 404, local model NDJSON
  streaming, read tool execution, read-only write denial, admin unlock, OpenCode read-only
  enforcement, write proposal → pending-block → cancel → approve → model continuation → DB update
  + audit rows, cold-start confirmation gate, OpenCode API read-only chat + session reset, lock.
