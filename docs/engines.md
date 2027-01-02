# Engines

The router registers eight engine providers through `AddBackendEngines`
(`LR.Providers/ServiceCollectionExtensions.cs`). `ServerEngine.Ollama` is reserved and has no
provider. A **server** is one engine install on a machine (local or a remote node agent) plus its
port; a **preset** carries the model path, typed llama.cpp-style fields, and engine-specific
`EngineSettings`. The server form validates the engine folder described below.

There is no standalone Engines page in the dashboard and no instance-level build/update UI or
`EngineBuildHub`. Engine folders are prepared directly (or by the backend/agent build pipeline);
built-in compile recipes are still seeded and reconciled at startup, and descriptor
`SupportsManagedBuilds` flags which engines have that metadata (`llama.cpp`, Strata, vLLM,
TensorFold, stable-diffusion.cpp; Basalt, audio.cpp and Transformers are manual installs only).

## Summary

| Engine | Modality | Typical models | Install folder | Managed build metadata | Remote agents |
|---|---|---|---|---|---|
| llama.cpp (incl. Dory/Prisml forks) | Text | `.gguf` (chat, embeddings, rerank, decision, vision) | folder containing `llama-server(.exe)` | yes | yes |
| Strata | Text | Qwen3.8-Flash-Next `.gguf` prepared by Strata, or `strata-*.json` | Strata checkout with `serve/server.py` and `.venv` | yes | existing run configs only |
| Basalt | Text | single-file `.basalt` pack | folder with `bin/basalt(.exe)`, `serve/`, `data/` | no | yes |
| audio.cpp | Audio | self-contained audio.cpp `.gguf` | folder containing `audiocpp_server(.exe)` | no | yes |
| Transformers | Text | local Hugging Face checkpoint folder | Python venv with `serve.py` | no | yes |
| vLLM | Text | Hugging Face id or local checkpoint | vLLM venv (Linux/WSL) or Docker install folder | yes | yes |
| TensorFold | Text | TensorFold checkpoint folder or HF repo id | unpacked `tensorfold-native` install | yes | yes |
| stable-diffusion.cpp | Image | `.gguf`/`.safetensors` diffusion model and components | folder containing `sd-server(.exe)` | yes | yes |

`EngineModality` is `Text` (chat APIs), `Image` (`/v1/images/generations` and Playground
Image/Video) or `Audio` (audio APIs and Playground audio modes). Image and audio presets route
only to matching endpoints and are excluded from chat-only listings such as Ollama `/api/tags`;
`/v1/models/capabilities` reports every modality with its metadata.

## llama.cpp (`ServerEngine.LlamaCpp`)

- Runs `llama-server` (Windows `llama-server.exe`). The Dory and Prisml forks are separate
  `LlamaCpp` servers with their own executable folders; they are not separate enums.
- Preset settings use the typed `ModelPreset` fields (context, sampling, GPU layers, KV cache
  types, flash attention, speculative decoding, LoRA, multimodal `mmproj`, chat template,
  reasoning, parallel slots, embeddings, etc.) plus `extraArgs`/environment in the advanced
  sections. Engine-specific `EngineSettings` section is not used.
- llama.cpp `/props`, `/slots` and `/metrics` feed context/slot capacity, live prefill (PP) and
  generation (TG) rates, and the context-aware queue. An optional `--metrics` is a fallback for
  builds whose `/slots` lack prefill progress.
- Supports context-aware queuing (`Gateway:ContextAwareQueuing`) and embeddings
  (`/v1/embeddings`, `/api/embed`, `/api/embeddings`), image inputs, and System One decision
  models (`/v1/systemone`).
- Realtime voice: `GET /v1/realtime` (WebSocket) reverse-proxies llama.cpp's native OpenAI
  Realtime-style endpoint to audio/omni presets (e.g. LFM3-Omni). The gateway resolves `?model=`
  (or `X-Model`), applies API-key scoping and normal routing/cold-start/queue/lease semantics,
  then pumps text and binary frames both ways. Only metadata is logged (message/byte counts,
  durations, close status — never frames). A running model with `modalities.audio` in `/props`
  qualifies automatically; a preset can opt in/out with `EngineSettings["llamacpp.realtime"]`
  (`true`/`false`, form field "Realtime voice") to allow cold start without a live `/props` read.
  Session limits live in `Gateway:RealtimeMaxSessionSeconds` (default 3600),
  `Gateway:RealtimeIdleTimeoutSeconds` (default 300) and `Gateway:RealtimeConnectTimeoutSeconds`
  (default 30). Browser origins are restricted to same-host/loopback unless listed in
  `Gateway:RealtimeAllowedOrigins`; native clients without an `Origin` header are allowed.

## Strata (`ServerEngine.Strata`)

- [Strata](https://github.com/Niko1221/Strata) offloads dormant MoE experts to host RAM. The
  install folder is a Strata checkout containing `START-HERE.bat`, `serve/server.py` and the
  `.venv` created by Strata's setup; the router launches `.venv` Python with
  `serve/server.py --engine strata --config <run config>` on the assigned port.
- A preset's model path is normally a Qwen3.8-Flash-Next `.gguf` from the library. The first
  start prepares it with Strata's `setup.py --gguf-dir` (build pack, shared MTP draft layer, run
  config) and caches that per preset until the model, Strata settings or install changes. A path
  that already is a `strata-*.json` run config is used as-is.
- `EngineSettings`: `strata.context`, `strata.gpu`, `strata.vision` (`none`/`gpu`/`cpu`),
  `strata.kv` (`int8`/`q4_0`/`k8v4`), `strata.lowRam`
  (`auto`/`on`/`off`/`resident`/`mmap`), `strata.parallel`; blank values use Strata's recommendation.
- Strata mirrors llama.cpp `/props` and `/slots`, so slot/KV usage and prefill tracking work.
  Existing run configs can run on remote agents; Strata's own model preparation is local-only.
  An API key in the run config or `STRATA_API_KEY` is read for local configs and sent automatically.

## Basalt (`ServerEngine.Basalt`)

- Runs Basalt (or the community Basalt-Ada fork) as `bin/basalt serve PACK` (Windows
  `bin\basalt.exe`). The install folder must contain `bin/basalt(.exe)`, `serve/` and `data/`.
  It serves single-file `.basalt` packs, not GGUFs.
- `EngineSettings`: `basalt.kv` (`int8`/`fp16`/`nvfp4`/`k8v4`/`k8v5`),
  `basalt.reasoningEffort` (`none`/`low`/`medium`/`high`/`xhigh`/`max`), `basalt.drafter`
  (`dflash2`/`mtp`), `basalt.spec` (verify window, `0` disables drafting), `basalt.pleIo`
  (`direct`/`ram`), `basalt.vision` (`dynamic`/`cpu`), `basalt.gpu`, `basalt.maxRunning`
  (1–64), `basalt.extraArgs` (one token per line), `basalt.environment` (`NAME=value` per line).
- The provider passes `serve PACK --alias router-model --host ... --port ...`, the preset's
  context/sampling values as server defaults, the Basalt settings, and always
  `--request-lines --health-loading 503`. Router-owned flags and protected environment variables
  are rejected from extra args/env. Requests are rewritten to `router-model`.
- Readiness uses the `[server] weights loaded` and `[server] ready http://...` lines. Basalt
  mirrors llama.cpp `/health`, `/props` and `/slots` (and exposes `prompt_tokens`/`prefill_done`
  progress used for live PP). Startup timeout 20 minutes; supports remote agents.

## audio.cpp (`ServerEngine.AudioCpp`)

- Runs `audiocpp_server` (Windows `audiocpp_server.exe`) with one model per server:
  `--no-ui --host ... --port ... --backend ... --family ... --task ... --mode ... --model PACK
  --model-id router-model --log`, plus preset settings. Model path is a self-contained audio.cpp
  GGUF (`general.architecture = audiocpp`). There is no managed installer; the folder must hold
  the server executable and matching CUDA runtime DLLs/libraries.
- `EngineSettings`: `audio.family` and `audio.task` are required. Tasks:
  `gen`, `tts`, `clon`, `vc`, `svc`, `s2s`, `asr`, `align`, `diar`, `sep`, `cls`, `vad`, `midi`,
  `svs`. `audio.mode`: `offline` (default) or `streaming`. `audio.backend`: `cuda` (default),
  `cpu`, `vulkan`, `hip`, `rocm`, `metal`, `sycl`, `webgpu`. Optional: `audio.device`,
  `audio.threads`, `audio.loadOptions`, `audio.sessionOptions`, `audio.requestOptions`
  (`key=value` per line), `audio.busyTimeoutMs`, `audio.maxLoadedModels` (default 1),
  `audio.extraArgs`, `audio.environment`.
- ACE Music convenience mappings (valid only when `audio.family=ace_music`): `audio.lora` →
  `ace_music.lora`, `audio.loraScale` → `ace_music.lora_scale`, `audio.memSaverLevel` (0/1/2) →
  `ace_music.mem_saver_level` (preferred over deprecated `mem_saver`), `audio.perfMode`
  (`off`/`cuda_perf`) → `ace_music.perf_mode`. Explicit `audio.sessionOptions` keys win.
- v0.9.9 request options include `stop_after` (`abc`/`semantic`/`audio`), `export_semantic`,
  `abc`/`abc_file`, `generate_score`, `stream_chunk_policy`, `stream_frames_per_event`.
  `offline` supports score/semantic export; `streaming` is for live playback/streaming audio.
- One request at a time per server (`MaxConcurrentRequests = 1`); readiness is `/health` (the
  eager CLI loads the model before serving). Requests rewrite `model` to `router-model`. Startup
  timeout 10 minutes.
- Gateway routes: `POST /v1/audio/speech`, `POST /v1/audio/transcriptions[/details]`,
  `POST /v1/audio/tasks/run|stream|batch`, `GET /v1/audio/voices?model=...`. The Playground
  provides capability-driven Music, Speech, Transcribe and Audio → Audio modes.

## Transformers (`ServerEngine.Transformers`)

- Runs a local Hugging Face checkpoint behind the small Python wrapper in the parent repo's
  `deploy/transformers-server/` (`serve.py`, `install.sh` for Linux CPU torch,
  `install-windows.ps1` for Windows CUDA torch). The install folder must contain `bin/python` +
  `serve.py` on Linux or `Scripts\python.exe` + `serve.py` on Windows. It exists for custom
  architectures that need `trust_remote_code=True` and have no GGUF/vLLM path.
- `EngineSettings`: `transformers.device` (`auto`/`cpu`/`cuda`), `transformers.dtype`
  (`float32` default, `bfloat16`, `float16`), `transformers.enableThinking` (default true),
  `transformers.trustRemoteCode` (default true), `transformers.maxConcurrent` (default 1),
  `transformers.extraArgs`, `transformers.environment`, and
  `transformers.systemPromptAddendum` (appended to every request's system message). Router-owned
  flags are rejected.
- Model path is a local Hugging Face model folder (`config.json`, weights, tokenizer, custom
  modeling code), not a GGUF. The wrapper serves `/health`, `/v1/models` and
  `/v1/chat/completions`; the served model name is the preset name. Streaming is token-by-token,
  reasoning is returned as `reasoning_content`, and OpenAI `tools`/`tool_calls` are translated to
  and from the model's `<tool_call>` blocks. The wrapper caches the system prompt between turns.
- Readiness is `/health`; startup timeout 10 minutes; max concurrency comes from the preset.
  Supports remote agents (paths are built with the node's OS separators; the model folder must be
  readable on the node). The wrapper needs only the OpenAI chat surface, so llama.cpp `/props`,
  `/slots` and context/slot capacity reporting are not used.
- `trust_remote_code=True` executes Python from the model folder: only point it at trusted
  checkpoints. Per-request `chat_template_kwargs` is not forwarded; change the preset's reasoning
  setting and restart.

## vLLM (`ServerEngine.Vllm`)

- [vLLM](https://github.com/vllm-project/vllm) runs `vllm serve` for Hugging Face model ids or
  local model folders, with its own batching. Linux runs a venv natively; on Windows an install
  lives inside a WSL distro (`\\wsl.localhost\<distro>\...`) or a native `vllm-windows` venv; Intel
  GPUs use a Docker Desktop install. Install folder must resolve to a `.venv` with a `vllm`
  executable (or the Docker layout).
- `EngineSettings`: `vllm.maxModelLen`, `vllm.gpuMemoryUtilization`, `vllm.dtype`,
  `vllm.toolCallParser`, `vllm.autoToolChoice`, `vllm.reasoningParser`, `vllm.trustRemoteCode`,
  `vllm.maxConcurrentRequests` (default 64), `vllm.extraArgs`, `vllm.environment`. Recipe
  provenance keys (`vllm.recipe*`, `vllm.savedRecipe*`, `vllm.minVersion`, `vllm.vramGb`) are
  stored for saved recipes; recipes come from recipes.vllm.ai and fill the preset once when
  applied, so a saved preset starts without the recipe site. Router-owned flags
  (`--host`, `--port`, `--served-model-name`, `--model`, ...) and variables like `LD_PRELOAD` are
  dropped from recipe/preset extras; `VLLM_USE_RUST_FRONTEND` is left out because that frontend
  rejects Anthropic-format requests.
- Every server runs under the fixed name `llm-router`; requests rewrite `model` to it. First start
  can download a whole checkpoint (startup timeout 4 hours); gated models use the Hugging Face
  token stored in model-library settings. vLLM has no llama.cpp `/props`/`/slots`; the in-flight
  limit is the preset's max concurrent requests. Supports remote agents and Docker containers
  (container names based on the server port, removed when stopped).

## TensorFold (`ServerEngine.TensorFold`)

- [TensorFold](https://github.com/ashhart/TensorFold) runs `tensorfold-native serve` for its own
  checkpoint formats (MLX, NVFP4/FP8, EXL3, …) with external-drafter speculative decoding and a
  prompt cache. Install folder is an unpacked release (`bin/tensorfold-native` + `lib/`), a source
  build (`zig-out/native`), or the Intel XPU Docker build folder. Official releases cover Linux
  x86_64/aarch64 and Apple-silicon macOS; Windows is built from a recipe or Docker.
- Model path is a Hugging Face repo id (optionally `owner/name@revision`) or a complete checkpoint
  folder. `tensorfold-native serve` never downloads: when the repo id is missing from the HF cache,
  Linux/macOS launches a small `pull`-then-serve wrapper according to `tensorfold.pull`
  (`missing` default, `always`, `never`); Windows source builds start directly, so pull first.
  Gated models use the model-library Hugging Face token.
- `EngineSettings`: `tensorfold.context`, `tensorfold.parallel` (also in-flight limit, default 8),
  `tensorfold.maxTokens`, `tensorfold.thinking` (`on`/`off`), `tensorfold.reasoningEffort`
  (`minimal`/`low`/`medium`/`high`/`xhigh`/`max`), `tensorfold.drafter`,
  `tensorfold.vision`, `tensorfold.promptCacheGib` (0 disables prompt cache),
  `tensorfold.wddmChunkMb` (sets `NEOReadDebugKeys=1` and `ForceWddmHugeChunkSizeMB` for Intel
  WSL/Docker), `tensorfold.pull`, `tensorfold.extraArgs`, `tensorfold.environment`,
  `tensorfold.vramGb` (memory-group estimate; there are no single files to measure). Protected
  variables (`HF_TOKEN`, `HF_ENDPOINT`, `PATH`, loader variables) and router-owned flags are
  rejected.
- Every server runs as `router-model`; requests rewrite `model`. TensorFold serves OpenAI chat and
  Anthropic messages; the router reads token counts from streamed usage. Resolved context comes
  from `/v1/models`; there is no `/props` or `/slots`. Startup timeout 4 hours. Supports remote
  agents (Intel XPU Docker image is local-only).

## stable-diffusion.cpp (`ServerEngine.StableDiffusionCpp`)

- [stable-diffusion.cpp](https://github.com/leejet/stable-diffusion.cpp) runs `sd-server` for
  images and video. Install folder is an unpacked release (`sd-server(.exe)`); official releases
  cover CPU/CUDA/Vulkan/ROCm on Windows, CPU/CUDA/Vulkan/ROCm on Linux, Metal on macOS; recipes
  cover other backends (e.g. SYCL). The Linux x64 CUDA archive
  (`sd-…-bin-Linux-Ubuntu-<ver>-x86_64-cuda<N>.zip`) bundles its CUDA runtime and `libgomp` with
  an `$ORIGIN` RPATH, so it needs no companion archive or local CUDA toolkit. It serves
  `/v1/images/generations`, plus `/sdapi/v1/*` and native `/sdcpp/v1/*` job APIs.
- Model path is the main model: a full checkpoint (`-m`, SD 1.x/2.x/SDXL) or a standalone
  diffusion model (`--diffusion-model`, Flux/SD3/Qwen-Image/Z-Image/…) paired with components.
  `EngineSettings`: `sd.modelRole` (`auto`/`checkpoint`/`diffusion`), `sd.vae`, `sd.clipL`,
  `sd.clipG`, `sd.t5xxl`, `sd.llm`, `sd.taesd`, `sd.loraDir`; generation defaults `sd.width`,
  `sd.height`, `sd.steps`, `sd.cfgScale`, `sd.guidance`, `sd.samplingMethod`, `sd.scheduler`,
  `sd.seed`, `sd.clipSkip`, `sd.flowShift`, `sd.negativePrompt`; performance `sd.type`,
  `sd.threads`, `sd.flashAttn`, `sd.offloadToCpu`, `sd.clipOnCpu`, `sd.vaeOnCpu`, `sd.vaeTiling`,
  `sd.mmap`, `sd.eagerLoad` (default true; passes `--eager-load` so the model is loaded before
  sd-server logs "listening on" — set `false` only for a build without the flag), `sd.extraArgs`.
- `POST /v1/images/generations` returns OpenAI `{"created":...,"data":[{"b64_json":...}]}` (no
  `response_format: "url"`); common extras (`negative_prompt`, `seed`, `steps`, `cfg_scale`,
  `guidance`, `sampler`/`sample_method`, `scheduler`) are passed in `<sd_cpp_extra_args>` unless
  the request prompt supplies its own block. Images/video from the Playground use the native job
  API via `/api/playground/generation/*`. One job at a time per server
  (`MaxConcurrentRequests = 1`); startup timeout 10 minutes; supports remote agents.

## Model compatibility

`ModelEngineSupport.For` decides which engines a library model can run:

- `.gguf`: llama.cpp for chat/embedding/reranking/decision and projectors; stable-diffusion.cpp
  for diffusion models and components; audio.cpp for audio models; Strata also for
  Qwen3.8-Flash-Next GGUFs.
- `.safetensors`: stable-diffusion.cpp diffusion checkpoints/components.
- Checkpoint folder: TensorFold, and vLLM unless the quantization is MLX-only.

Models are classified by `ModelKindClassifier` into Chat, Embedding & Rerank, Decision, Image,
Audio and companion components, which drives the Model library tabs and preset model pickers.

## Adding an engine

1. Append a value to `ServerEngine` (persisted; never renumber) and register an `IEngineDescriptor`
   in `AddBackendEngines`.
2. Implement an `IBackendProvider` (usually deriving from `ManagedServerProviderBase`) with launch
   args, readiness, optional request rewrite/health hooks.
3. Add a preset-form section partial/ID if the engine has `EngineSettings` beyond the shared
   typed fields.
4. For optional build metadata, implement `IEngineInstallHandler`/release-profile support and
   built-in recipe seeding; the current fork does not expose an Engines UI.
