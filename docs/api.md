# API, auth, health and metrics

## Listeners and ports

The repository `appsettings.json` sets `Gateway:Port` to **5053** (admin dashboard, Razor Pages,
SignalR hubs, admin APIs, `/health`, `/metrics`) and `Gateway:RoutingPort` to **5054** (public
protocol API: `/v1/*` and Ollama `/api/*`). When `RoutingPort` is `0` or equal to `Port`, both
surfaces share one port. With a split port, the router checks the actual connection port: routing
paths return 404 on the admin port and admin paths return 404 on the routing port (`/health` is
allowed on both).

`Gateway:EnabledProtocols` selects `OpenAI`, `Claude`, `Ollama` (empty enables all three; OpenAI
also maps the Responses API, images, audio, realtime voice and `/v1/systemone`).

## Protocol routes

### OpenAI-compatible (and router extensions)

| Method | Path | Notes |
|---|---|---|
| POST | `/v1/chat/completions` | Streaming/non-streaming chat and vision; OpenAI `tools`/`tool_calls` (`function` tools only) |
| POST | `/v1/embeddings` | Embedding presets |
| POST | `/v1/images/generations` | stable-diffusion.cpp image presets; base64 `b64_json` response |
| GET | `/v1/realtime?model=<preset>` | WebSocket proxy to a llama.cpp audio/omni preset's native `/v1/realtime` (see below) |
| GET | `/v1/models` | Enabled, available presets by name (preferred replica per preset name; filtered by API-key model access) |
| GET | `/v1/models/capabilities` | Per-preset context/budget, modality, tool/vision/reasoning/realtime support, loaded/load state (includes audio/image modalities; excludes decision-only text models) |
| POST | `/v1/systemone` | TypeSafe/Jev decision API (non-streaming; decision models) |

`/v1/completions` is **not mapped** (404).

### Realtime voice (llama.cpp WebSocket)

`GET /v1/realtime` upgrades to a WebSocket and reverse-proxies llama.cpp's native
`/v1/realtime` endpoint (OpenAI Realtime-style events) for a llama.cpp audio/omni preset (for
example LFM3-Omni). The client names the model with `?model=<preset>` (or the `X-Model` header)
and uses the same `Authorization: Bearer` / `x-api-key` auth as other routes. The gateway
resolves and scopes the preset, routes/cold-starts/queues it like any request, and holds its
concurrency slot for the whole session. Rejections before the upgrade are standard HTTP JSON
errors (400 missing/unsupported model, 401/403 auth/origin, 404 unknown model, 429 queue full,
503 unavailable, 504 queue/connect timeout); the backend WebSocket is opened before the client is
upgraded.

- A llama.cpp preset qualifies when its loaded server reports `modalities.audio` in `/props`, or
  when it opts in with `EngineSettings["llamacpp.realtime"] = "true"` (the preset form's
  "Realtime voice" select; `false` disables). The opt-in permits cold start when no live `/props`
  is available.
- Text and binary frames (including fragments) are forwarded in both directions, unchanged.
  Messages over 16 MiB, sessions idle for `Gateway:RealtimeIdleTimeoutSeconds` (default 300), or
  sessions longer than `Gateway:RealtimeMaxSessionSeconds` (default 3600) are closed cleanly.
- Client disconnects cancel the backend socket and release the slot. Only metadata is logged:
  model, server, message/binary counts, byte counts, duration and close state — never audio,
  transcripts or frame payloads.
- Browser `Origin` headers are accepted for loopback and same-host origins plus
  `Gateway:RealtimeAllowedOrigins`; other origins get 403. Native clients that send no `Origin`
  header are allowed. The router's API key is never forwarded; a preset's own backend
  `--api-key` (if configured) is sent as a bearer token to llama.cpp. Backends are reached
  directly over the LAN/loopback WebSocket, same trust boundary as the plain HTTP backend APIs.

### OpenAI Responses API

`POST /v1/responses`, `GET /v1/responses/{id}`, `DELETE /v1/responses/{id}`,
`POST /v1/responses/{id}/cancel`. Stateful conversation chains use the same Chat Completions
plumbing; only `function`-type tools are supported. The Conversations API is not implemented.

### Anthropic-compatible

`POST /v1/messages` (streaming and non-streaming, tool use). The Claude handler does not map a
separate model-list endpoint.

### Audio (audio.cpp presets)

All routes require the preset name in `model` and only route to `EngineModality.Audio` presets:

| Method | Path | Notes |
|---|---|---|
| POST | `/v1/audio/speech` | TTS/speech (JSON, may stream) |
| POST | `/v1/audio/transcriptions` | Multipart form or JSON; forwarded as the same backend path |
| POST | `/v1/audio/transcriptions/details` | Detail variant of transcription |
| POST | `/v1/audio/tasks/run` | Native audio.cpp task run (`/v1/tasks/run`) |
| POST | `/v1/audio/tasks/stream` | Native streaming task run (`/v1/tasks/stream`, JSON/SSE) |
| POST | `/v1/audio/tasks/batch` | Batch task run (`/v1/tasks/batch`) |
| GET | `/v1/audio/voices?model=<preset>` | Voice listing from backend `/v1/audio/voices` |

Audio requests go through the normal router (cold start, queue, API-key model scope, request
logging) and the provider rewrites `model` to `router-model`.

### Ollama-compatible

`POST /api/chat`, `POST /api/generate`, `GET /api/tags`, `POST /api/show`, `POST /api/embed`,
`POST /api/embeddings` (legacy), `GET /api/ps`, `GET /api/version`. `GET /api/tags` lists chat
presets only (no image/audio/decision-only presets). `GET /api/version` reports a fixed
Ollama-compatible version (`0.9.0`) so clients that gate discovery on a minimum version work.

## Model resolution and errors

A model name is a preset name (or alias). The router resolves it to a preset/server, cold-starts
the server when allowed, queues when capacity is full, and routes across replicas/fallbacks by
priority and load. Common errors:

| Status | Code | Meaning |
|---|---|---|
| 400 | `model_not_supported` | Preset kind doesn't match the endpoint (e.g. chat request for an image/audio model) |
| 403 | model/authentication error body | API key is valid but not allowed to use that preset |
| 404 | `model_not_found` | No available preset/alias with that name |
| 429 | `queue_full` | Request queue is at `Gateway:MaxQueueSize` (with `Retry-After`) |
| 503 | `model_unavailable` | Cold start failed or model path is unavailable (includes reason) |
| 504 | `queue_timeout` | Waited longer than `Gateway:QueueTimeoutSeconds` |

Unavailable model paths (missing drive/mount, permission, I/O, timeout) are marked unavailable and
hidden from `/v1/models`; they stay unavailable until **Scan library root** on the Model library
page triggers a manual re-check. `/health` triggers a throttled availability probe without
auto-restoring them.

## Authentication and API keys

`Gateway:RequireApiKey` (default `false`) enables `ApiKeyAuthFilter` on the OpenAI, Responses,
Claude, Ollama and audio route groups. When enabled, clients must send either:

```http
Authorization: Bearer <key>
```

or

```http
x-api-key: <key>
```

Keys are created on the **API Keys** page, shown once on creation/regeneration, stored hashed, and
can be enabled/disabled, deleted, restricted to selected presets or allowed all models, and
inspected on per-key usage reports. A valid key scoped to other models gets 403 for a disallowed
preset. Dashboard pages, Playground admin endpoints, `/health`, `/metrics` and agent endpoints are
not behind this filter; agent endpoints authenticate with the enrollment token or per-agent
secret headers.

## Admin APIs and hubs

- **Playground admin API** (`/api/playground/*`, admin port, no API-key filter): `/presets`,
  `/chat`, `/runs`, `/runs/delete`, `/runs/export`, `/audio/run`, `/audio/capabilities`,
  `/presets/{presetId}/capabilities`, `/audio/voices[/{presetId}]`, `/media/{id}`,
  `/generation/capabilities`, `/generation/run`. See [playground.md](playground.md).
- **Benchmark registry API** (`/api/benchmarks/*`, admin port, no API-key filter): file-backed
  registry of profiles, quality cases, promoted samples and blind-listening ratings (root
  `BenchmarkRegistry:RootPath` → env `LR_BENCHMARK_ROOT` → walk-up `benchmarks/cases`):
  - `GET /cases` — all cases with summary fields and, for `quality` cases, their subjects (the protocol is served with the evaluation pairs response).
  - `POST /promote` — body `{ runId, caseId, subjectId, notes? }`; copies a saved Playground media
    run into the artifact root as an immutable sample. Returns `{ ok, sampleId, alreadyPromoted,
    message, artifactSha256? }` or 400 `{ error }`.
  - `GET /evaluations/{evaluationId}/pairs?rater=marco` — blind randomized A/B pairs for the
    rater (`evaluation`, `rater`, `totalPairs`, `ratedPairIds`, `pairs[]` with sample URLs only,
    no model/preset names).
  - `POST /evaluations/{evaluationId}/ratings` — body `{ rater, pairId, displayedA, displayedB,
    criteria, notes, listenMs }` (`criteria` values `a`/`b`/`tie`/`both_bad`, `overall` required);
    appends to the rater's JSONL log.
  - `GET /evaluations/{evaluationId}/summary` — counts and per-criterion contender
    wins/losses/ties/both_bad, win rate with Wilson 95% CI, and Bradley–Terry score.
  - `GET /evaluations/{evaluationId}/artifacts/{sampleId}` — archived media stream (path-checked).
  Dashboard pages: `/Features/Benchmarks/Index` and `/Features/Benchmarks/Evaluate?case=...&rater=...`.
- **Stats JSON** (admin): `/api/stats/prompt-throughput`, `/api/stats/gen-throughput`,
  `/api/stats/context-usage`, `/api/stats/latency`, `/api/stats/token-breakdown`,
  `/api/stats/usage-report`, `/api/stats/key-usage`.
- **Node telemetry** (`GET /api/stats/node-telemetry?from=<ISO>&to=<ISO>[&agentId=<guid>]`, admin,
  no API-key filter): returns `{ from, to, bucketSeconds, nodes: [{ agentId, name, online,
  lastSeenAt, latest, points }] }`. `latest` is null or the last sample; each sample/point carries
  `timestamp`, `cpuPercent`, `cpuTemperatureC`, `memoryUsedBytes`, `memoryTotalBytes`, `gpuCount`,
  `gpuName`, `gpuUtilizationPercent`, `gpuTemperatureC`, `gpuMemoryUsedBytes`,
  `gpuMemoryTotalBytes`, `gpuMemoryFreeBytes`, `gpuPowerWatts`, `gpuPowerLimitWatts`,
  `gpuSmClockMhz`, `gpuMemClockMhz`, `gpuPstate`, `gpuThrottleReasons[]`, `cpuPackageWatts`
  (missing readings are null; throttle reasons exclude the idle bit). `points` are bucketed by
  `bucketSeconds` for the requested range; optional `agentId` filters to one node. Telemetry is
  sampled every `Gateway:NodeTelemetryIntervalSeconds` (default 5) and retained for
  `Gateway:NodeTelemetryRetentionDays` (default 14). The Monitoring → Nodes page reads this
  endpoint.
- **SignalR hubs**: `/serverHub` (server lifecycle updates), `/modelDownloadHub` (model download
  progress), `/statsHub` (live statistics: `ReceiveStatUpdate` for request throughput and
  `ReceiveNodeTelemetry` for live node health `{ agentId, name, online, lastSeenAt, latest }`, with
  `latest` using the same sample fields as above).
- **Agent HTTP surface**: `/agent/install.sh`, `/agent/install.ps1`, `/agent/enroll`,
  `/agent/connect` (WebSocket), `/agent/package/{rid}`, `/agent/model-file/{modelId}/{index}`,
  handoff/claim endpoints under `/agent/claims/*`, `/agent/detach-notice`,
  `/agent/takeover/request`; the agent-side direct listener is `/agent/direct/handoff` on port
  5056 with header `X-LR-Direct-Token`.

## `/health`

`GET /health` always returns HTTP 200 with JSON; inspect `status` and `ready`:

- `status`: `healthy` (a server is running and healthy), `idle` (nothing loaded; normal after idle
  unload), `degraded` (no servers configured, some servers errored while others remain usable,
  configured model paths unavailable, or a node offline/standby/moving), or `unhealthy` (a server
  is running but unhealthy, or no usable server remains).
- `ready`: mirrors "a server is running" (healthy or not; the `status` distinguishes).
- `models`: `presetsAvailable`, `presetsUnavailable`, `libraryMissing`, `checkedAt`, and
  `unavailable[]` with name/server/path/reason. Probe failures are generic (missing path,
  permission, I/O, timeout) for local and agent paths.
- `nodes[]`: id, name, enabled, state (`online`/`offline`/`moving`/`standby`), label,
  lastSeenAt/lastRemoteAddress, handoff target/URL/since/summary/note.
- `servers[]`: name, status, healthy, agentId, nodeState.

## `/metrics`

`GET /metrics` on the admin listener returns Prometheus text (`text/plain; version=0.0.4`):

- `lr_up`, `lr_queue_depth`, `lr_presets_total`
- `lr_server_status{name}` (0 idle, 1 starting, 2 running, 3 stopping, 4 error),
  `lr_server_healthy{name}`
- `lr_prompt_tokens_per_second{server}`, `lr_generation_tokens_per_second{server}` (live value
  when present, otherwise last completed request; series omitted when unknown),
  `lr_speed_phase{server}` (0 idle, 1 prefilling, 2 generating)
- `lr_draft_acceptance_ratio{server,preset}` (0..1) and
  `lr_draft_mean_accepted_len{server,preset}` — speculative-decoding values from the last
  completed request for that server/preset (not live; series omitted when that request reported
  no draft counters)
- `lr_process_working_set_bytes`, `lr_uptime_seconds`
- Counters: `lr_requests_total{preset,server,protocol,endpoint,outcome}`,
  `lr_request_errors_total{preset,server,error_type}`,
  `lr_tokens_total{preset,server,direction}` (`prompt`/`completion`/`cached`),
  `lr_queue_rejected_total{reason}`, `lr_memory_admission_rejected_total{server,preset,reason}`
- Histograms: `lr_request_duration_seconds{preset,server}`,
  `lr_time_to_first_token_seconds{preset,server}` (backend TTFT),
  `lr_queue_wait_seconds{preset,outcome}`,
  `lr_cold_start_seconds{server,preset,result}` (`ok`/`error`/`cancelled`)
- Node gauges from the latest telemetry sample: `lr_node_online{node}`,
  `lr_node_gpu_temperature_celsius{node}`, `lr_node_gpu_power_watts{node}`,
  `lr_node_gpu_power_limit_watts{node}`, `lr_node_gpu_vram_used_bytes{node}`,
  `lr_node_gpu_vram_total_bytes{node}`, `lr_node_gpu_vram_free_bytes{node}`,
  `lr_node_cpu_temperature_celsius{node}`,
  `lr_node_cpu_package_watts{node}`, `lr_node_memory_used_bytes{node}`,
  `lr_node_memory_total_bytes{node}`, `lr_node_throttle_active{node,reason}`
- Measured server memory: `lr_server_vram_bytes{server}`, `lr_server_rss_bytes{server}`,
  `lr_server_vram_peak_bytes{server}`, `lr_server_rss_peak_bytes{server}`

All labels are bounded/truncated and each metric family has a series cap; raw model names,
error messages, API keys and payloads are never used as labels. The server cards use the same
live/last throughput values (`PP (current)`/`PP (last)`, `TG`) fed by `ILiveSpeedTracker` and
provider runtime refresh (`/slots` progress for llama.cpp and Basalt, `/metrics` for PolyStrata,
with llama.cpp `--metrics` optional fallback).

The memory admission guard is controlled by `Gateway:MemoryGuardMode` (`Warn` default, `Off`,
`Enforce`), `MemoryGuardDeviceReserveMb` (512), `MemoryGuardHostReserveMb` (4096) and
`MemoryGuardTelemetryMaxAgeSeconds` (30). `Warn` evicts idle servers as before and logs when the
device or host budget is still exceeded; `Enforce` refuses the start with HTTP 503
`memory_group_insufficient` (`MemoryBudgetExceededException`). Legacies in
`ModelPresets.MemoryEstimateMb` are treated as a combined host+device floor; use
`DeviceMemoryEstimateMb`/`HostMemoryEstimateMb` for explicit splits.

## Examples

```bash
# list models (routing port)
curl http://127.0.0.1:5054/v1/models

# chat
curl http://127.0.0.1:5054/v1/chat/completions \
  -H 'Content-Type: application/json' \
  -d '{"model":"my-preset","messages":[{"role":"user","content":"Hello"}],"stream":true}'

# speech with an API key
curl http://127.0.0.1:5054/v1/audio/speech \
  -H 'Authorization: Bearer lr-...' -H 'Content-Type: application/json' \
  -d '{"model":"my-tts-preset","input":"Hello"}' --output speech.wav

# health and metrics (admin port)
curl http://127.0.0.1:5053/health
curl http://127.0.0.1:5053/metrics
```
