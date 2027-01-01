# Operations and deployment

## Running the router

The parent `ai-balancer` repository owns the site/installation flow (`install.sh` on Linux,
`install.ps1` on elevated Windows). It clones this fork at the commit pinned in `router.lock`,
builds it, renders machine configs, migrates/seeds the database and installs the service.

On Linux the router runs as the **systemd user service** `ai-balancer` (lingering enabled for the
router user), executing
`llm-router/LR.Application/bin/Release/net10.0/LR.Application --urls http://0.0.0.0:5053 ...`:

```bash
systemctl --user status ai-balancer
systemctl --user restart ai-balancer
journalctl --user -u ai-balancer -f
```

The unit and system-service alternative are in the parent `deploy/` directory. On Windows the
router runs as the auto-start LocalSystem service `LLMRouter` (scheduled tasks handle backup,
healthcheck and the preset watcher). For a published folder, `install-service.ps1` and
`uninstall-service.ps1` install/remove the `LLMRouter` Windows Service; service logs go to the
Windows Event Log (source `LLM Router`).

Listeners and URLs:

- Admin dashboard: `http://<host>:5053` (Razor Pages, SignalR, `/health`, `/metrics`, admin APIs)
- Routing gateway: `http://<host>:5054/v1` (and Ollama `/api/*`)
- `Gateway:RoutingPort` in `appsettings.json` controls the split; `0` serves everything on
  `Gateway:Port`. Port changes from the Settings page require a restart.

### Development

```bash
cd llm-router
dotnet build LR.slnx -c Release
dotnet test LR.slnx -c Release --no-restore

env ASPNETCORE_ENVIRONMENT=Production 'Logging__LogLevel__Microsoft.EntityFrameworkCore=Warning' \
  dotnet run --project LR.Application -c Release --no-build --no-launch-profile \
  --urls http://0.0.0.0:5053
```

Stop the installed service first so port 5053 is not bound twice. `--urls` is passed to the host;
Kestrel also configures `Gateway:Port` and `Gateway:RoutingPort` from configuration. Rebuild the
CSS pair with `cd LR.Application && npm install && npm run build:css` when editing styles
(`Styles/site.css` → `wwwroot/css/site.css`, both kept in the repo).

## Database

SQLite lives at `<AppDomain.CurrentDomain.BaseDirectory>/data/lr.db`; for the release build that
is `LR.Application/bin/Release/net10.0/data/lr.db`. EF migrations apply automatically at startup.

- `LR_DB_PATH=<path>` overrides the database file for normal startup, `--migrate-only` and EF
  tooling. Unset keeps the default path.
- `LR.Application --migrate-only` applies migrations, ensures the single-row `AgentSettings`
  (including creating the enrollment token when missing), prints `database migrated: <path>` and
  exits without binding ports; it is used by the installer's scratch/DB bootstrap.
- Back up before any write; use SQLite's `.backup` / the parent backup script rather than copying
  a live WAL database with the service running. Do not commit the DB.
- The DB is the source of truth for servers, presets, model library, API keys, request logs,
  statistics, playground runs and agent settings. `configs/machines.json` and
  `configs/manifest.json` in the parent repo are generated from the site, not hand-edited.

## Configuration

`LR.Application/appsettings.json` contains only `Logging`, `AllowedHosts` and `Gateway`; legacy
unbound sections (`ServerInstances`, `Presets`, `Routing`, `Backends`) were removed. Gateway keys:
`Port`, `RoutingPort`, `EnabledProtocols`, `MaxQueueSize`, `QueueTimeoutSeconds`,
`DefaultParallelSlots`, `RequireApiKey`, `EnableRequestLogging`, `LogFullPayloads`,
`RequestLogRetentionDays`, `BackendTimeoutSeconds`, `ContextAwareQueuing`,
`ContextUsageQueueThresholdPercent`, `NodeTelemetryIntervalSeconds`, `NodeTelemetryRetentionDays`.

The **Settings** page:

- **Display** — theme/timestamp zone stored in browser localStorage per client.
- **Request Logging** — enable logging, full payloads, retention days; **Run Cleanup Now** purges
  logs older than the retention setting.
- **API Gateway** — require API key, routing port, max queue size, queue timeout, default parallel
  slots, context-aware queuing and threshold. Save writes the `Gateway` section back to the app's
  `appsettings.json` (port changes take effect after restart).
- **Model Library** — root folder saved in the database (`ModelLibrarySettings`); used by
  background discovery and **Scan library root**.

Node telemetry: the router samples connected agents' CPU/memory/GPU usage and best-effort
temperatures every `Gateway:NodeTelemetryIntervalSeconds` seconds (default **5**) and keeps
samples for `Gateway:NodeTelemetryRetentionDays` days (default **14**). CPU and GPU temperatures
come from the agent's best-effort sensor reads; missing sensors or readings are stored as null and
shown as `—` on **Monitoring → Nodes**. Offline nodes retain their last recorded sample and are
labelled offline. Sampling uses the configured values from `appsettings.json`; changes take effect
on restart.

Playground media retention/size are environment variables, not appsettings:
`LR_PLAYGROUND_MEDIA_RETENTION_DAYS` (default 7) and `LR_PLAYGROUND_MEDIA_MAX_BYTES` (default
4 GiB). See [playground.md](playground.md).

## Benchmark registry

The **Benchmarks** page (`/Features/Benchmarks/Index`) and **Evaluate** page
(`/Features/Benchmarks/Evaluate?case=<evaluation-id>&rater=<rater>`) read a file-based registry
owned by the parent `ai-balancer` repository (`benchmarks/`):

- Discovery: `BenchmarkRegistry:RootPath` in `appsettings.json` → env `LR_BENCHMARK_ROOT` → walk
  up from the app base directory looking for a directory containing `benchmarks/cases`.
- Artifact root: `BenchmarkRegistry:ArtifactRoot` → env `LR_BENCHMARK_ARTIFACT_ROOT` →
  `<benchmark-root>/artifacts`. Promoted Playground media is copied there; samples and ratings are
  append-only (ratings are `evaluations/<id>/ratings/<rater>.jsonl`).
- The profile panel on **Presets → Edit** matches profiles by preset name
  (`GetProfileForPreset`); profiles are canonical files in git, not editable in the dashboard.
- Workflow: label Playground runs with a quality case/subject (`bench/<case>/<subject>`), click
  **Promote** on saved media runs in **Playground → History**, then rate blind A/B pairs on the
  Evaluate page. Win rates use Wilson 95% intervals and Bradley–Terry scores.
- If the registry directory is missing/unavailable, the pages show an empty/warning state; Preset
  Edit and Playground History keep working. Registry APIs live under `/api/benchmarks/*` (see
  [api.md](api.md)). Profiles, cases and performance runs are canonical files in the parent repo;
  the dashboard only reads them and appends promoted samples/ratings.

Health, metrics, auth and API routes: [api.md](api.md). Engines and preset settings:
[engines.md](engines.md).

## Wrappers, model paths and availability

Each server runs under a wrapper process (`LR.Wrapper` locally, `LR.Agent wrapper` on a remote
node) that supervises the backend, reports status/ports/logs, and survives router restarts. After a
router restart the router reconciles wrapper state and re-attaches to running servers; servers on
remote nodes remain `Reconnecting` until their node connects, and are not treated as warm
replicas.

Preset model paths (and configured draft/mmproj files) are probed for local or online-agent
servers. Missing paths (missing drive/mount, permission, I/O, timeout) are reported as generic
unavailable reasons: `/health` shows `degraded` and the `models.unavailable[]` list, the presets
are hidden from `/v1/models`, returns 503 `model_unavailable`, and are not cold-started. Recovery
is manual: click **Scan library root** on **Model library** (or the dashboard Scan action); periodic
checks do not auto-restore. On Windows nodes, keep NAS library permissions enumerable for the
LocalSystem service (the parent documentation covers the `nas-access` SFTP mount details).

## Remote agents

Agents are installed from the **Nodes** page one-liners (or the parent installer's node role):

```sh
curl -fsSL http://<router>:5053/agent/install.sh | sudo sh -s -- <enrollment-token>
```

```powershell
& ([scriptblock]::Create((irm 'http://<router>:5053/agent/install.ps1'))) -Token '<enrollment-token>'
```

- The agent dials out to `/agent/connect` (WebSocket) with its id/secret headers; inference
  traffic then goes directly from the router to `http://<node>:<port>`. Each server has its own
  wrapper process on the agent, so reconnects/updates do not stop backends.
- Enrollment exchanges the enrollment token once for a per-agent secret (stored hashed).
  Re-running the installer keeps the machine identity; regenerating the token does not affect
  enrolled agents.
- Node agent pages show machine health, GPUs/memory/disk, servers, models, activity, and actions
  for model download from Hugging Face, copying a model from the router library, registering an
  existing file, updating/deleting models, updating/restarting the agent, and handoff.
- **Ownership**: a node belongs to one main at a time. Clicking Start on a standby server requests
  a takeover from its current owner (owner approves/declines on Nodes; expires after 2 minutes).
  If the owner is unreachable, the receiver can use the node's direct listener
  `POST http://<node>:5056/agent/direct/handoff` with the saved `X-LR-Direct-Token` (or the
  **Force reclaim without asking** action). The old owner marks the node Standby, cancels jobs,
  stops wrappers/backends and releases GPU memory. The manual handoff-code flow also remains.
- **Offline unload**: after the agent loses router contact for 5 minutes
  (`LR_AGENT_DISCONNECTED_UNLOAD_MINUTES`, default 5, `0` disables) it locally stops wrappers and
  releases GPU memory; on reconnect the router re-attaches those servers as Idle with a reason.
  The direct listener port is configurable with `LR_AGENT_DIRECT_PORT` (default 5056);
  `agent.json` persists router identity, port and token.
- **Agent packages**: the router serves packages from `agent-packages/` next to the app
  (`Agents:PackageFolder` overrides). Agents with auto-update receive the router's package on
  connect after SHA-256 verification and restart; **Update now** does the same on demand.
  `.\publish-agents.ps1` publishes win-x64, win-arm64, linux-x64 and linux-arm64 packages (with a
  unique dev version by default; `-Rids` limits the list). Engine build jobs/recipes remain in the
  backend build pipeline; the old Agents engine-install action buttons and standalone Engines UI
  are removed.

## Security notes

- Gateway API-key auth is **off by default** (`RequireApiKey=false`); turn it on and create keys
  on **API Keys**, or restrict the network listener. The dashboard itself has no authentication
  and can start/stop engines and read logs: keep admin port 5053 on a trusted network.
- Admin/Playground endpoints are not behind the API-key filter; only the protocol route groups
  (OpenAI, Responses, Claude, Ollama and audio) are.
- Agent traffic uses plain HTTP/WebSocket with per-agent secrets in headers; keep nodes on a
  trusted LAN. `LogFullPayloads` defaults to `false`; enable it only with a privacy/storage plan.
- Do not expose engine HTTP ports (llama.cpp, vLLM, etc.) directly; they have no auth of their
  own.

## Troubleshooting

| Symptom | Checks |
|---|---|
| `503 model_unavailable` | Server logs; model path unavailable (mount/missing file) then click **Scan library root**; cold-start crash |
| `404 model_not_found` | Use an exact preset name/alias from `/v1/models`; check preset/server disabled or node unavailable |
| Request stuck/`504 queue_timeout` | Target engine still loading or queue full; check `/health`, `/metrics` `lr_queue_depth`, server logs, `QueueTimeoutSeconds` |
| Health `degraded` | `/health` JSON `servers[]`, `models.unavailable[]`, `nodes[]`; offline/standby node, errored server, or missing model path |
| Node offline | `Restart-Service LRAgent` on Windows or restart `lr-agent` on Linux; check Nodes page and firewall/URL reachability |
| Ports not listening / wrong surface | Confirm `Gateway:Port` and `Gateway:RoutingPort` in the app's `appsettings.json`; restart after port changes; `/health` responds on either listener, `/metrics` only on admin |
| Images/video missing after a while | Playground media retention (default 7 days) or 4 GiB cap cleanup; re-check `LR_PLAYGROUND_MEDIA_*` |
