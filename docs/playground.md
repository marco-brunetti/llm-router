# Playground

The Playground (`/Features/Playground`) is a unified multimodal workspace whose mode tabs are driven
by the selected preset and the engine capability documents. It is an admin-only page: its endpoints
live under `/api/playground/*` on the admin port, are not behind the API-key filter, and are
protected only by the dashboard's trust boundary (keep the dashboard on a trusted LAN).

Mode tabs (shown only when a preset of that kind exists):

- **Chat** — chat and vision presets; supports image/audio attachments when the model advertises
  them, streaming replies, TTFT/prompt/generation speeds, cache and draft stats. Benchmark runs
  can be tagged, repeated, compared on **History** (`/Features/Playground/History`) grouped by
  preset/label/command-line hash, and exported.
- **Music** — audio.cpp `gen` presets (ACE Music-style controls: description, lyrics/instrumental,
  output selection, generation settings, supplied ABC score, streaming playback).
- **Speech** — `tts` and `clon` presets; optional voice list, language and reference clip for
  cloning.
- **Transcribe** — `asr`/`align`/`diar` presets; audio upload and text/JSON/artifact downloads.
- **Audio → Audio** — remaining audio.cpp tasks (voice conversion, separation, audio-to-audio,
  etc.) with optional source/reference audio.
- **Image / Video** — stable-diffusion.cpp presets; image generation (batch, image-to-image) and
  video generation (frames/FPS, start/end frames) with progress previews, Stop and Re-run. The
  composer under the chat stays compact: the prompt box contains the prompt textarea and the
  init/reference image (or video first/end frame) attach buttons and removable thumbnails with a
  trash button, followed by Negative prompt and Generate/Stop/Re-run. Width, height, steps,
  guidance, sampler/scheduler, seed, kind, batch/video fields and advanced request JSON live in the
  right-sidebar **Generation settings** card above Benchmark so the transcript keeps the available
  height. **New chat** clears the transcript and the current mode's composer, saved draft, attached
  images/files and Re-run snapshot; editing image inputs invalidates Re-run so an old prompt or
  reference image cannot be reused accidentally.

Decision-only models are omitted from the Playground picker; use `POST /v1/systemone` for them.
There are no separate **Decide** or **Generate** pages in this fork — image/video generation is the
unified Playground's **Image / Video** mode.

## Routing and slots

Playground runs go through the same routing pipeline as public API requests: model resolution,
cold start, replica/fallback selection, queueing, API-key-independent admin logging, and the
server's concurrency slot. The slot is held until the job/run ends so idle unload and memory-group
eviction do not stop a model mid-run. Chat reuses `OpenAiHandler.HandleChatCompletionAsync`.
Closing the page/request cancels an in-flight image/video generation or audio stream on the server.

The model picker auto-selects the most recently active preset (from `PlaygroundRuns`,
`ApiRequestLogs` and live server activity), with a **Load model** action and a searchable list of
available presets.

## Admin endpoints

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/playground/presets` | Presets with modality, loaded state, capabilities, audio/image metadata, defaults, last-active flag |
| POST | `/api/playground/chat` | Chat completions through the gateway pipeline |
| POST | `/api/playground/runs` | Record/update a chat run |
| POST | `/api/playground/runs/delete` | Delete saved runs |
| GET | `/api/playground/runs/export` | Export runs as CSV |
| GET | `/api/playground/audio/capabilities` | Static audio capability per selected preset (`?presetId=`) |
| GET | `/api/playground/presets/{presetId}/capabilities` | Live audio capabilities when the preset is loaded, otherwise static metadata |
| GET | `/api/playground/audio/voices` / `/api/playground/audio/voices/{presetId}` | Voice IDs from backend `/v1/audio/voices` |
| POST | `/api/playground/audio/run` | Audio task run, streaming SSE events (`status`, `audioChunk`, `result`, `error`) |
| GET | `/api/playground/generation/capabilities?presetId=` | Loaded image/video model capabilities (modes, defaults, samplers, LoRAs, preview modes) |
| POST | `/api/playground/generation/run` | Image/video native job run over SSE (`status`, `preview`, `result`, `error`, `cancelled`) |
| GET | `/api/playground/media/{id}` | Serve stored media with HTTP Range support; `?download=1` adds attachment filename |

The audio run endpoint accepts JSON or multipart uploads. In audio.cpp `streaming` mode, generation
tasks without an audio input use the backend `/v1/tasks/stream` endpoint and forward audio chunks
as `audioChunk` SSE events for live playback. Results can include multiple named audio outputs and
ABC/semantic/text artifacts (scores, transcripts), each saved as media and downloadable. The SSE
response emits `: keepalive` comment frames every 5 seconds while waiting for a slow backend (offline
music/song generation can stay silent for minutes); this keeps Firefox/proxy streaming connections
alive (`Error in input stream` is otherwise thrown after ~10–12 s without body bytes). Clients
ignore comment frames.

## Media store

Generated audio, images, video and artifacts are saved by `PlaygroundMediaStore` under
`<BaseDirectory>/data/playground-media/` with opaque GUID ids and JSON sidecars (original name,
MIME, metadata). Served URLs are `/api/playground/media/{id}` (Range-capable) and
`/api/playground/media/{id}?download=1`.

- Allowed extensions: audio (`.wav`, `.mp3`, `.flac`, `.ogg`, `.opus`, `.m4a`), images
  (`.png`, `.jpg`, `.jpeg`, `.webp`, `.gif`), video (`.mp4`, `.webm`, `.avi`), MIDI
  (`.mid`, `.midi`), and artifacts (`.abc`, `.json`, `.txt`, `.bin`).
- Upload limits: 256 MiB multipart upload (`MultipartBodyLengthLimit` 512 MiB); inline voice
  reference audio is limited to 5 MiB in the Playground.
- Retention: expired media is deleted after **7 days** by default
  (`LR_PLAYGROUND_MEDIA_RETENTION_DAYS`, 1–3650), and the store is capped at **4 GiB** by default
  (`LR_PLAYGROUND_MEDIA_MAX_BYTES`) by deleting the oldest media groups. Cleanup runs at startup
  and hourly (`PlaygroundMediaCleanupService`), and opportunistically on save at most once per hour.
- Request-log rows for audio/image requests redact bulky inline payloads and base64 data; the
  generated media files remain in the media store until retention/cap cleanup.
