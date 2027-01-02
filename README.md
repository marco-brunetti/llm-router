# LLM Router (ai-balancer fork)

LLM Router is a local AI gateway and dashboard that routes OpenAI-, Anthropic- and
Ollama-compatible requests to inference servers on one or more machines. It is a fork of
[`sockless-coding/llm-router`](https://github.com/sockless-coding/llm-router) pinned in the parent
`ai-balancer` repository by `router.lock`.

The router owns the SQLite database, Razor Pages dashboard, public gateway, request queue, routing,
model presets, model library, request logs/statistics, local wrappers and the connections to
remote node agents. The **admin/dashboard** listener defaults to port **5053**; the **routing**
listener (when `Gateway:RoutingPort` is split from `Gateway:Port`) defaults to port **5054**.
`Gateway:RoutingPort = 0` serves routing and admin traffic on one port.

## Architecture

```mermaid
flowchart TB
    UI["Razor Pages dashboard · 5053<br/>Presets/Models · Playground · Nodes · Monitoring · Benchmarks · Settings<br/>/health · /metrics"]
    Gateway["Gateway · 5054<br/>/v1/* · /api/* (Ollama) · /health"]
    Routing["Routing engine<br/>priority · replicas · fallback · queue · memory groups"]
    Services["Server / preset / model-library managers<br/>SQLite (data/lr.db)"]
    Providers["8 providers<br/>llama.cpp · Strata · Basalt · audio.cpp · Transformers<br/>vLLM · TensorFold · stable-diffusion.cpp"]
    Wrapper["LR.Wrapper · LR.Agent<br/>per-server process supervision (local or remote)"]
    Backend["llama-server · Strata · basalt · audiocpp_server · serve.py<br/>vllm · tensorfold-native · sd-server"]

    UI --> Services
    Gateway --> Routing --> Services --> Providers --> Wrapper --> Backend
```

### Projects

| Project | Responsibility |
|---|---|
| `LR.Application` | ASP.NET Core app: Razor Pages, protocol endpoints (`Pages/Api`), SignalR hubs, hosted services, Playground/admin APIs, Windows Service hosting |
| `LR.Core` | Domain models, EF Core/SQLite (`LRDbContext`), routing/queue, server/preset/model-library/availability services, engine-build/agent/wrapper protocol |
| `LR.Providers` | Engine descriptors and providers for all eight engines, shared `ManagedServerProviderBase` (wrapper launch, health, request forwarding) |
| `LR.Wrapper` | Standalone per-server supervisor process; keeps backends alive across router restarts |
| `LR.Agent` | Remote node service: dials home over WebSocket, runs wrappers/local jobs, serves install/update packages |
| `LR.Core.Tests` | xUnit tests for routing, providers, agents, parsing and services |

## Supported engines

Eight engine providers are registered by `AddBackendEngines`. `ServerEngine.Ollama` is reserved
and has no provider. There is no standalone **Engines** page in the dashboard: a server points at
an engine folder/install (validated by the engine descriptor) and the router launches it through
the wrapper. Engine build metadata and built-in compile recipes remain for the backend/agent build
pipeline, but the old instance-level build/update UI, `EngineBuildHub`, Devices page and Updates
page are intentionally not part of this fork.

| Engine (`ServerEngine`) | Serves | Models / install folder |
|---|---|---|
| **llama.cpp** (`LlamaCpp`) | Chat, embeddings, rerank, vision, System One decisions | `.gguf`; `llama-server` folder. The Dory and Prisml forks are also `LlamaCpp` servers with their own executable/install folders. |
| **Strata** (`Strata`) | Chat (MoE offload) | Qwen3.8-Flash-Next `.gguf` prepared by Strata's `setup.py`, or an existing `strata-*.json` run config; Strata checkout with `serve/server.py` and `.venv` |
| **Basalt** (`Basalt`) | Chat, vision | Single-file `.basalt` packs; folder containing `bin/basalt(.exe)` (manual install) |
| **audio.cpp** (`AudioCpp`) | Music, speech/TTS, cloning, transcription, audio-to-audio | Self-contained audio.cpp `.gguf`; folder with `audiocpp_server(.exe)` (manual install) |
| **Transformers** (`Transformers`) | Chat, reasoning, tool calls for custom HF checkpoints | Local Hugging Face folder; Python venv with `serve.py` from `deploy/transformers-server/` (manual install) |
| **vLLM** (`Vllm`) | Chat with vLLM batching | Hugging Face id/checkpoint; venv/WSL/Docker install; saved recipes from recipes.vllm.ai |
| **TensorFold** (`TensorFold`) | Chat with speculative decoding and prompt cache | TensorFold checkpoint folder or HF repo id; release, source build or Docker install |
| **stable-diffusion.cpp** (`StableDiffusionCpp`) | Images and video | `.gguf`/`.safetensors` diffusion models/components; `sd-server` folder |

Engine-specific install layouts, preset `EngineSettings` keys, limits and remote-agent support are
documented in [`docs/engines.md`](docs/engines.md).

## Dashboard

The sidebar contains these current pages:

- **Dashboard** — fleet summary and server cards: start/stop/restart, disable or disable-and-stop,
  live status/logs, active preset and throughput, plus links to create/edit/detail server pages.
- **Nodes** — enrollment token and one-line Linux/Windows agent installers, node health,
  servers/models on each node, agent update/restart, node ownership and handoff/takeover flows,
  and model download/copy/register actions.
- **Presets** — per-server launch profiles; the preset name is the model ID clients send. Create,
  edit, start (sets the active preset), restart and delete presets. Supports aliases/fallback
  presets, priority overrides, admission placement (`Resident`/`Offload`/`Batch`), memory groups
  and idle unload.
- **Model library** (under Presets) — local model files and checkpoint folders, metadata and
  type filters (chat, embedding/rerank, decision, image, audio, companion files), engine badges,
  local import, library-root scan, and missing-path availability. Missing models stay unavailable
  until **Scan library root** is clicked.
- **Playground** — unified multimodal workspace with mode tabs driven by the selected preset:
  **Chat** (incl. vision), **Music**, **Speech**, **Transcribe**, **Audio → Audio**, and
  **Image / Video**. Includes uploads, streaming audio playback, generated-media storage/download,
  Chat benchmark runs and **History** (with **Promote** for saved media runs). Benchmark case/subject
  selectors label runs `bench/<case>/<subject>` for promotion into the registry.
  See [`docs/playground.md`](docs/playground.md).
- **Monitoring** — **Charts** (prompt/generation throughput, context usage, latency, token
  breakdown), **Nodes** (per-node CPU/RAM/GPU load and temperature history, live health cards via
  `/statsHub`; samples default to every 5 s and are retained 14 days), and **Requests** (filterable
  request log with per-request detail).
- **Benchmarks** — file-based benchmark registry under the parent repo's `benchmarks/` directory
  (`BenchmarkRegistry:RootPath` / `LR_BENCHMARK_ROOT`): profile cards (also shown on Presets Edit),
  quality cases, performance runs, and blind A/B listening evaluations at
  `/Features/Benchmarks/Evaluate` with ratings and win-rate/Wilson-CI/Bradley–Terry summaries.
  Empty/error state when the registry directory is unavailable. See [`docs/api.md`](docs/api.md)
  and [`docs/operations.md`](docs/operations.md).
- **API Keys** — create model-scoped or all-model keys, enable/disable, regenerate, delete and
  inspect per-key usage.
- **Settings** — Display preferences (theme/timestamp zone in the browser), Request Logging
  (enabled, full payloads, retention, cleanup), API Gateway (require API key, routing port, queue
  size/timeout, default parallel slots, context-aware queuing), and Model Library root folder.
- **Assistant** — floating chat button in the lower-right corner of every page
  (`/api/assistant/*`, admin listener only). Answers questions from a compact live router snapshot
  and read-only tools; model selector offers local gateway presets (defaults to the running model;
  cold-start/swap requires confirmation) or the optional OpenCode API adapter (read-only, cloud
  provider warning). `Read + write` mode requires admin unlock (Guided Development admin token) and
  proposes server lifecycle / allowlisted preset-field changes through explicit Approve/Cancel
  cards with an `AssistantAuditEvents` audit trail. See [`docs/router-assistant.md`](docs/router-assistant.md).

Routing resolves a preset name to a server, cold-starts it when allowed, queues when capacity is
full, and evicts least-recently-used idle servers in a memory group when VRAM is needed. Replica
pools sharing a preset name prefer priority then load; queued requests can be admitted on any
replica in the pool.

## Gateway and API

The public routing API is mapped on the routing listener (5054 in the current configuration) and is
split from the admin UI when `Gateway:RoutingPort` differs from `Gateway:Port`. Exact routes,
authentication, health and metrics are in [`docs/api.md`](docs/api.md); highlights:

| Protocol | Endpoints |
|---|---|
| OpenAI | `POST /v1/chat/completions`, `POST /v1/embeddings`, `POST /v1/images/generations`, `GET /v1/realtime` (WebSocket), `GET /v1/models`, `GET /v1/models/capabilities` |
| OpenAI Responses | `POST /v1/responses`, `GET /v1/responses/{id}`, `DELETE /v1/responses/{id}`, `POST /v1/responses/{id}/cancel` |
| Anthropic | `POST /v1/messages` |
| System One | `POST /v1/systemone` (decision models, non-streaming) |
| Audio | `POST /v1/audio/speech`, `POST /v1/audio/transcriptions`, `POST /v1/audio/transcriptions/details`, `POST /v1/audio/tasks/run`, `POST /v1/audio/tasks/stream`, `POST /v1/audio/tasks/batch`, `GET /v1/audio/voices?model=...` |
| Ollama | `POST /api/chat`, `POST /api/generate`, `GET /api/tags`, `POST /api/show`, `POST /api/embed`, `POST /api/embeddings`, `GET /api/ps`, `GET /api/version` |

`/v1/completions` is **not mapped** (returns 404); use `/v1/chat/completions`. Protocols can be
restricted with `Gateway:EnabledProtocols` (`OpenAI`, `Claude`, `Ollama`; empty enables OpenAI,
Responses, Claude and Ollama). Tool calling supports `"function"` tools only; the Conversations
API and OpenAI built-in tools are not implemented.

When `Gateway:RequireApiKey` is enabled, keys created on **API Keys** are required on the
OpenAI/Responses/Claude/Ollama/audio routes via `Authorization: Bearer <key>` or `x-api-key`. Keys
can allow all models or only selected presets. Admin pages, Playground endpoints, `/health` and
`/metrics` are dashboard/admin surfaces and are not behind the API-key filter.

SignalR hubs: `/serverHub` (server lifecycle), `/modelDownloadHub` (download progress),
`/statsHub` (live statistics: `ReceiveStatUpdate` and `ReceiveNodeTelemetry`). `/health` and
`/metrics` are documented in [`docs/api.md`](docs/api.md).

## Build, run and deploy

### Requirements

- .NET 10.0 SDK (build/test and runtime)
- Node.js/npm only when rebuilding `LR.Application/wwwroot/css/site.css`
- Git; on the parent installation flow, Python 3.11+ for the installer scripts

### Build and test

```bash
cd llm-router
dotnet build LR.slnx -c Release
dotnet test LR.slnx -c Release --no-restore
```

Rebuild the Tailwind stylesheet pair (`Styles/site.css` → `wwwroot/css/site.css`) when editing
styles:

```bash
cd LR.Application
npm install
npm run build:css
```

### Run in the foreground

```bash
cd llm-router
env ASPNETCORE_ENVIRONMENT=Production 'Logging__LogLevel__Microsoft.EntityFrameworkCore=Warning' \
  dotnet run --project LR.Application -c Release --no-build --no-launch-profile \
  --urls http://0.0.0.0:5053
```

The app applies pending SQLite migrations on startup and listens on `Gateway:Port` (5053) and,
when set, `Gateway:RoutingPort` (5054). Use `--no-launch-profile` outside Visual Studio.

### Fork deployment (parent `ai-balancer` repo)

The parent repo is the deployment source of truth: `install.sh` / `install.ps1` clone the fork at
the `router.lock` commit, build it, render `configs/*.json` from the site file, migrate/seed the DB
and install services. On Linux the router runs as the `ai-balancer` systemd user service (lingering
enabled); on Windows as the auto-start LocalSystem `LLMRouter` service plus scheduled tasks. The
standalone `install-service.ps1` / `uninstall-service.ps1` scripts install or remove the Windows
service for a published folder.

- Default DB: `AppDomain.CurrentDomain.BaseDirectory/data/lr.db`
  (`LR.Application/bin/Release/net10.0/data/lr.db` for the release build).
- `LR_DB_PATH=<path>` overrides the SQLite path for normal startup and EF tooling.
- `LR.Application --migrate-only` applies migrations, ensures the single-row `AgentSettings`
  (including an enrollment token when missing), prints `database migrated: <path>` and exits
  without binding ports. The installer's database phase uses it with a scratch DB path.
- `--urls` sets the host URL; the repository `appsettings.json` configures `Gateway:Port` (5053),
  `Gateway:RoutingPort` (5054), queue/logging/auth defaults and contains only `Logging`,
  `AllowedHosts` and `Gateway` (legacy unbound sections were removed).
- The **Settings** page writes its Gateway fields back to the app's `appsettings.json` and the model
  library root to the database. Port changes take effect after a restart.

Deployment, DB backups, systemd/Windows details and operational notes:
[`docs/operations.md`](docs/operations.md).

## Remote agents

An agent is a small service on another machine that runs servers for the router. Add a machine
from **Nodes** (copy the Linux or Windows installer command with the enrollment token) or run the
node installer from the parent repo. The agent dials out to `/agent/connect` over WebSocket, so it
works behind NAT; inference traffic goes directly from the router to `http://<node>:<port>`.

- Enrollment exchanges the token once for a per-agent secret (stored hashed). Re-running the
  installer keeps the machine's identity.
- Each server gets its own wrapper process on the agent, so router/agent restarts and reconnects do
  not kill running backends; the router re-attaches after reconnect.
- Nodes own their running work on one router at a time. The Nodes page supports handoff codes,
  busy-node approval, direct takeover requests and a node `:5056` direct fallback with the saved
  token; offboarding stops wrappers/backends and releases GPU memory. An agent disconnected from
  its router for 5 minutes locally unloads running model wrappers (`LR_AGENT_DISCONNECTED_UNLOAD_MINUTES`,
  default 5, `0` disables).
- Agent packages live in `agent-packages/`; `.\publish-agents.ps1` builds win-x64, win-arm64,
  linux-x64 and linux-arm64 packages for development. Agents with auto-update swap to the router's
  package on connect.

More detail: [`docs/operations.md`](docs/operations.md).

## Documentation

- [`docs/engines.md`](docs/engines.md) — engine install layouts, model types and preset settings
- [`docs/api.md`](docs/api.md) — public API, auth/API keys, `/health`, `/metrics`, hubs, admin APIs
- [`docs/playground.md`](docs/playground.md) — Playground modes, capability endpoints, media store
- [`docs/operations.md`](docs/operations.md) — deployment, DB/env flags, agents, settings, security

## License

MIT — see [LICENSE](LICENSE).
