using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.DependencyInjection;

using LR.Application.Services;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;
using LR.Core.Services.EngineBuilds;
using LR.Providers.AudioCpp;

namespace LR.Application.Pages.Api;

/// <summary>
/// Playground audio endpoints: capability/voice discovery, audio run SSE, and media serving.
/// Runs go through normal routing and slot leasing, and generated audio/artifacts are saved in the
/// media store (served with Range support).
/// </summary>
public static class PlaygroundAudioEndpoints
{
    private static readonly JsonSerializerOptions EventJson = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan RouteRetryInterval = TimeSpan.FromSeconds(1);
    // Firefox aborts a fetch/ReadableStream response after ~10–12 s with no body bytes
    // ("Error in input stream"), and offline audio tasks can stay silent for minutes.
    private static readonly TimeSpan SseKeepAliveInterval = TimeSpan.FromSeconds(5);

    public static RouteGroupBuilder MapPlaygroundAudioEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/audio/run", RunAudioAsync);
        group.MapGet("/audio/capabilities", GetCapabilitiesAsync);
        group.MapGet("/presets/{presetId:guid}/capabilities", GetCapabilitiesAsync);
        group.MapGet("/audio/voices", GetVoicesAsync);
        group.MapGet("/audio/voices/{presetId:guid}", GetVoicesAsync);
        group.MapGet("/media/{id}", GetMedia);
        return group;
    }

    private static async Task GetCapabilitiesAsync(HttpContext http, Guid presetId, IServerManager serverManager,
        IPresetManager presetManager, IEngineCatalog engines, CancellationToken ct)
    {
        var preset = presetManager.GetById(presetId);
        if (preset is null)
        {
            http.Response.StatusCode = 404;
            await http.Response.WriteAsJsonAsync(new { error = "Preset not found." }, ct);
            return;
        }
        var owner = serverManager.GetAllInstances().FirstOrDefault(s => s.Id == preset.ServerInstanceId);
        EngineModality? modality = owner is null ? null : engines.ModalityOf(owner.Engine);
        if (modality != EngineModality.Audio)
        {
            var loadState = owner is { Status: ServerStatus.Running } && owner.ActivePresetId == presetId;
            await http.Response.WriteAsJsonAsync(new
            {
                presetId = preset.Id,
                name = preset.Name,
                modality = modality?.ToString().ToLowerInvariant() ?? "text",
                loaded = loadState,
                server = owner?.Name,
                serverStatus = owner?.Status.ToString(),
            }, ct);
            return;
        }

        var server = owner is { Status: ServerStatus.Running } && owner.ActivePresetId == presetId ? owner : null;
        var task = AudioPresetSettings.TaskOf(preset);
        var family = AudioPresetSettings.FamilyOf(preset);
        var mode = AudioPresetSettings.ModeOf(preset);
        if (server is null || serverManager.GetProvider(server.Id) is not AudioCppProvider provider)
        {
            await http.Response.WriteAsJsonAsync(new
            {
                presetId = preset.Id,
                name = preset.Name,
                modality = "audio",
                loaded = false,
                server = owner?.Name,
                serverStatus = owner?.Status.ToString(),
                task,
                family,
                mode,
                sessionOptions = AudioPresetSettings.SessionOptionsOf(preset),
                requestOptions = AudioPresetSettings.RequestOptionsOf(preset),
                engineSettings = preset.EngineSettings,
            }, ct);
            return;
        }

        try
        {
            var (status, body) = await SendJsonAsync(provider, HttpMethod.Get,
                "/v1/models?include_params=true&include_session_params=true&include_session_options=true", null, ct);
            if ((int)status is < 200 or >= 300)
            {
                await http.Response.WriteAsJsonAsync(new
                {
                    presetId = preset.Id, name = preset.Name, modality = "audio", loaded = true,
                    server = server.Name, serverStatus = server.Status.ToString(), task, family, mode,
                    error = AudioCppProvider.AudioError(body) ?? $"audio.cpp returned {(int)status}.",
                    sessionOptions = AudioPresetSettings.SessionOptionsOf(preset),
                    requestOptions = AudioPresetSettings.RequestOptionsOf(preset),
                }, ct);
                return;
            }
            if (JsonNode.Parse(body) is JsonObject root && root["data"] is JsonArray data && data.FirstOrDefault() is JsonObject model)
            {
                await http.Response.WriteAsJsonAsync(new
                {
                    presetId = preset.Id,
                    name = preset.Name,
                    modality = "audio",
                    loaded = true,
                    server = server.Name,
                    serverStatus = server.Status.ToString(),
                    task,
                    family,
                    mode,
                    sessionOptions = AudioPresetSettings.SessionOptionsOf(preset),
                    requestOptions = AudioPresetSettings.RequestOptionsOf(preset),
                    engineSettings = preset.EngineSettings,
                    model = model.DeepClone(),
                    @params = model["params"]?.DeepClone(),
                }, ct);
                return;
            }
            await http.Response.WriteAsJsonAsync(new
            {
                presetId = preset.Id, name = preset.Name, modality = "audio", loaded = true,
                server = server.Name, serverStatus = server.Status.ToString(), task, family, mode,
                raw = body,
                sessionOptions = AudioPresetSettings.SessionOptionsOf(preset),
                requestOptions = AudioPresetSettings.RequestOptionsOf(preset),
                engineSettings = preset.EngineSettings,
            }, ct);
        }
        catch (Exception ex)
        {
            await http.Response.WriteAsJsonAsync(new
            {
                presetId = preset.Id, name = preset.Name, modality = "audio", loaded = true,
                server = server.Name, serverStatus = server.Status.ToString(), task, family, mode,
                error = ex.Message,
                sessionOptions = AudioPresetSettings.SessionOptionsOf(preset),
                requestOptions = AudioPresetSettings.RequestOptionsOf(preset),
            }, ct);
        }
    }

    private static async Task GetVoicesAsync(HttpContext http, Guid presetId, IServerManager serverManager,
        IPresetManager presetManager, CancellationToken ct)
    {
        var preset = presetManager.GetById(presetId);
        var owner = preset is null ? null : serverManager.GetAllInstances().FirstOrDefault(s => s.Id == preset.ServerInstanceId);
        if (preset is null || owner is null || owner.Status != ServerStatus.Running || owner.ActivePresetId != presetId ||
            serverManager.GetProvider(owner.Id) is not AudioCppProvider provider)
        {
            await http.Response.WriteAsJsonAsync(new { voices = Array.Empty<object>(), loaded = false }, ct);
            return;
        }
        try
        {
            var (status, body) = await SendJsonAsync(provider, HttpMethod.Get,
                "/v1/audio/voices?model=" + Uri.EscapeDataString(AudioPresetSettings.ServedModelName), null, ct);
            if ((int)status is < 200 or >= 300)
            {
                await http.Response.WriteAsJsonAsync(new
                {
                    voices = Array.Empty<object>(), loaded = true,
                    error = AudioCppProvider.AudioError(body) ?? $"audio.cpp returned {(int)status}.",
                }, ct);
                return;
            }
            http.Response.ContentType = "application/json; charset=utf-8";
            await http.Response.WriteAsync(body, ct);
        }
        catch (Exception ex)
        {
            await http.Response.WriteAsJsonAsync(new { voices = Array.Empty<object>(), loaded = true, error = ex.Message }, ct);
        }
    }

    private static IResult GetMedia(string id, HttpRequest request, PlaygroundMediaStore store)
    {
        var media = store.Get(id);
        if (media is null) return Results.NotFound(new { error = "Media not found." });
        var download = request.Query["download"].FirstOrDefault() is "1" or "true";
        var name = string.IsNullOrWhiteSpace(media.FileName) ? media.Id + Path.GetExtension(media.Path) : media.FileName;
        return Results.File(media.Path, media.Mime, download ? name : null, enableRangeProcessing: true);
    }

    private static async Task RunAudioAsync(
        HttpContext http,
        IServerManager serverManager,
        IPresetManager presetManager,
        IEngineCatalog engines,
        IApiRequestLogger requestLogger,
        GatewaySettings gatewaySettings,
        PlaygroundMediaStore mediaStore,
        ILoggerFactory loggerFactory,
        CancellationToken _)
    {
        var ct = http.RequestAborted;
        var logger = loggerFactory.CreateLogger(typeof(PlaygroundAudioEndpoints));
        AudioRunInput? input;
        try
        {
            input = await ParseInputAsync(http.Request, ct);
        }
        catch (Exception ex)
        {
            http.Response.StatusCode = 400;
            await http.Response.WriteAsJsonAsync(new { error = ex.Message }, ct);
            return;
        }
        if (input is null || input.PresetId == Guid.Empty)
        {
            http.Response.StatusCode = 400;
            await http.Response.WriteAsJsonAsync(new { error = "Missing presetId." }, ct);
            return;
        }

        var preset = presetManager.GetById(input.PresetId);
        if (preset is null)
        {
            http.Response.StatusCode = 404;
            await http.Response.WriteAsJsonAsync(new { error = "Preset not found." }, ct);
            return;
        }
        var owner = serverManager.GetAllInstances().FirstOrDefault(s => s.Id == preset.ServerInstanceId);
        if (owner is null || engines.ModalityOf(owner.Engine) != EngineModality.Audio)
        {
            http.Response.StatusCode = 400;
            await http.Response.WriteAsJsonAsync(new { error = "Not an audio.cpp audio preset." }, ct);
            return;
        }

        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        // The keepalive loop and the request handler share the response body; serialize writes so
        // comment frames can never split an event frame.
        using var eventCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var eventToken = eventCts.Token;
        using var sendLock = new SemaphoreSlim(1, 1);
        async Task WriteRawAsync(string text)
        {
            await sendLock.WaitAsync(eventToken);
            try
            {
                await http.Response.WriteAsync(text, eventToken);
                await http.Response.Body.FlushAsync(eventToken);
            }
            finally
            {
                sendLock.Release();
            }
        }
        async Task Send(string evt, object data)
        {
            var frame = $"event: {evt}\ndata: {JsonSerializer.Serialize(data, EventJson)}\n\n";
            await WriteRawAsync(frame);
        }
        async Task KeepAliveAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(SseKeepAliveInterval);
                while (await timer.WaitForNextTickAsync(eventToken))
                    await WriteRawAsync(": keepalive\n\n");
            }
            catch (OperationCanceledException) when (eventToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                // A failed keepalive means the connection is gone; stop the backend work too.
                logger.LogDebug(ex, "Playground audio SSE keepalive stopped for preset {Preset}", preset.Name);
                try { eventCts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        var task = AudioPresetSettings.TaskOf(preset) ?? "gen";
        var family = AudioPresetSettings.FamilyOf(preset) ?? "";
        var mode = AudioPresetSettings.ModeOf(preset) ?? "offline";
        var taskKind = AudioPresetSettings.KindOfTask(task);
        var sw = Stopwatch.StartNew();
        var coldStart = !(owner.Status == ServerStatus.Running && owner.ActivePresetId == preset.Id);
        var logId = Guid.Empty;
        double loadMs = 0;
        var keepAliveTask = KeepAliveAsync();

        try
        {
            var scopeFactory = http.RequestServices.GetRequiredService<IServiceScopeFactory>();
            using var decision = await AcquireServerAsync(preset, scopeFactory, serverManager, Send, eventToken);
            var server = decision.Server;
            loadMs = sw.Elapsed.TotalMilliseconds;
            if (serverManager.GetProvider(server.Id) is not AudioCppProvider provider)
            {
                await Send("error", new { message = $"{server.Name}'s engine has no audio.cpp provider." });
                return;
            }

            var request = BuildTaskRequest(input, task, family);
            var hasAudioInput = !string.IsNullOrEmpty(input.AudioBase64);
            var useStreaming = mode == "streaming" && !hasAudioInput && task is "gen" or "tts" or "clon";
            var sfx = useStreaming ? null : AudioPresetSettings.SfxSettingsOf(preset);
            AudioSfxWindow? sfxWindow = null;
            if (sfx is not null)
            {
                sfxWindow = AudioSfxPostProcessor.ApplyWindow(request, sfx);
                logger.LogInformation(
                    "SFX window for {Preset}: requested {Requested}s, sending {Window}s",
                    preset.Name, sfxWindow.Value.RequestedSec, sfxWindow.Value.WindowSec);
            }
            var backendPath = useStreaming ? "/v1/tasks/stream" : "/v1/tasks/run";
            var payload = new JsonObject
            {
                ["model"] = AudioPresetSettings.ServedModelName,
                ["request"] = request,
            };
            if (useStreaming)
            {
                payload["stream_format"] = "sse";
                payload["include_artifacts"] = true;
            }

            try
            {
                logId = await requestLogger.LogIncomingAsync(ApiProtocol.OpenAI, $"/api/playground/audio/run/{task}",
                    RedactRequest(payload), preset.Name);
                await requestLogger.LogTranslatedPayloadAsync(logId, RedactRequest(payload));
            }
            catch { }

            using var backendCts = CancellationTokenSource.CreateLinkedTokenSource(eventToken);
            var timeout = BackendPolicyResolve(gatewaySettings, preset);
            if (timeout > 0) backendCts.CancelAfter(TimeSpan.FromSeconds(timeout));

            await Send("status", new { phase = "generating", server = server.Name, task, family, mode, streaming = useStreaming });

            var retrySeeds = sfx is not null && sfxWindow is { } seedWin
                ? AudioSfxPostProcessor.RetrySeedsFor(seedWin.Seed, sfx)
                : Array.Empty<long>();
            var currentSeed = sfxWindow?.Seed ?? 0;
            JsonObject? result = null;
            AudioSfxTrimResult? sfxTrim = null;

            for (var attempt = 0; ; attempt++)
            {
                if (attempt > 0)
                {
                    var retrySeed = retrySeeds[attempt - 1];
                    AudioSfxPostProcessor.SetSeed(request, retrySeed);
                    currentSeed = retrySeed;
                    logger.LogInformation(
                        "SFX retry for {Preset}: attempt {Attempt}, seed {Seed}",
                        preset.Name, attempt + 1, retrySeed);
                    await Send("status", new
                    {
                        phase = "generating", server = server.Name, task, family, mode,
                        streaming = useStreaming, attempt = attempt + 1, seed = retrySeed,
                    });
                }

                var json = payload.ToJsonString();
                var response = await provider.SendBackendAsync(
                    HttpMethod.Post, backendPath,
                    new StringContent(json, Encoding.UTF8, "application/json"),
                    HttpCompletionOption.ResponseHeadersRead, backendCts.Token);

                if (!response.IsSuccessStatusCode)
                {
                    var errorBody = await response.Content.ReadAsStringAsync(backendCts.Token);
                    response.Dispose();
                    var message = AudioCppProvider.AudioError(errorBody) ?? $"audio.cpp returned {(int)response.StatusCode}.";
                    await SendErrorAsync(requestLogger, logId, message, (int)response.StatusCode);
                    await Send("error", new { message });
                    return;
                }

                result = null;
                if (useStreaming && response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(backendCts.Token);
                    using var reader = new StreamReader(stream);
                    var lastPartialText = "";
                    var sentStreamingStatus = false;
                    while (!eventToken.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(backendCts.Token);
                        if (line is null) break;
                        if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
                        var data = line[5..].Trim();
                        if (data.Length == 0 || data == "[DONE]") continue;
                        JsonNode? node;
                        try { node = JsonNode.Parse(data); } catch { continue; }
                        if (node is not JsonObject obj) continue;
                        var type = obj["type"]?.GetValue<string>();
                        if (type == "error")
                        {
                            var message = AudioCppProvider.AudioError(data) ?? "audio.cpp streaming error.";
                            await Send("error", new { message });
                            await SendErrorAsync(requestLogger, logId, message, 502);
                            response.Dispose();
                            return;
                        }
                        if (type == "task.stream.event" && obj["event"] is JsonObject evt)
                        {
                            var partial = evt["partial_text"] is JsonObject pt ? pt["text"]?.GetValue<string>() : null;
                            if (!string.IsNullOrEmpty(partial))
                            {
                                var delta = partial.StartsWith(lastPartialText, StringComparison.Ordinal)
                                    ? partial[lastPartialText.Length..]
                                    : partial;
                                lastPartialText = partial;
                                if (delta.Length > 0) await Send("text", new { delta, text = partial });
                            }
                            if (evt["audio"] is JsonValue av && av.TryGetValue<string>(out var chunk) && chunk.Length > 0)
                            {
                                if (!sentStreamingStatus)
                                {
                                    sentStreamingStatus = true;
                                    await Send("status", new { phase = "streaming", server = server.Name, task });
                                }
                                await Send("audioChunk", new { audio = chunk, mime = "audio/wav" });
                            }
                        }
                        else if (type == "task.stream.done" && obj["result"] is JsonObject res)
                        {
                            result = res;
                        }
                    }
                }
                else
                {
                    var body = await response.Content.ReadAsStringAsync(backendCts.Token);
                    try
                    {
                        if (JsonNode.Parse(body) is JsonObject obj)
                            result = obj.TryGetPropertyValue("result", out var inner) && inner is JsonObject innerObj ? innerObj : obj;
                    }
                    catch (JsonException ex)
                    {
                        var message = $"audio.cpp returned invalid JSON: {ex.Message}";
                        await SendErrorAsync(requestLogger, logId, message, 502);
                        await Send("error", new { message });
                        response.Dispose();
                        return;
                    }
                }
                response.Dispose();

                if (result is null)
                {
                    const string message = "audio.cpp returned no result.";
                    await SendErrorAsync(requestLogger, logId, message, 502);
                    await Send("error", new { message });
                    return;
                }

                if (sfx is not null && sfxWindow is { } win)
                {
                    sfxTrim = AudioSfxPostProcessor.TrimResult(result, sfx, win.RequestedSec, win.WindowSec);
                    if (sfxTrim.Status == AudioSfxTrimStatus.Silent && attempt < retrySeeds.Count)
                    {
                        logger.LogWarning(
                            "SFX trim for {Preset}: silent at seed {Seed} ({Detail}); retrying with seed {RetrySeed}",
                            preset.Name, currentSeed, sfxTrim.Message ?? "silence", retrySeeds[attempt]);
                        continue;
                    }
                }
                break;
            }

            if (sfx is not null && sfxWindow is { } finalWin)
            {
                var trim = sfxTrim ?? AudioSfxPostProcessor.TrimResult(result!, sfx, finalWin.RequestedSec, finalWin.WindowSec);
                switch (trim.Status)
                {
                    case AudioSfxTrimStatus.Trimmed:
                        logger.LogInformation(
                            "SFX trim for {Preset}: onset {OnsetMs:F1}ms, peak {Peak}, {OutputFrames} frames @ {SampleRate}Hz",
                            preset.Name, trim.Info?.OnsetMs ?? 0, trim.Info?.Peak ?? 0,
                            trim.Info?.OutputFrames ?? 0, trim.Info?.SampleRate ?? 0);
                        break;
                    case AudioSfxTrimStatus.Silent:
                    {
                        var message = $"The model returned only silence after {retrySeeds.Count + 1} attempt(s). Try another seed or a shorter description.";
                        logger.LogWarning("SFX trim for {Preset}: {Detail}", preset.Name, trim.Message ?? message);
                        await SendErrorAsync(requestLogger, logId, message, 502);
                        await Send("error", new { message });
                        return;
                    }
                    default:
                        logger.LogWarning("SFX trim for {Preset} skipped ({Status}): {Detail}",
                            preset.Name, trim.Status, trim.Message ?? "no detail");
                        break;
                }
            }

            var saved = await SaveResultMediaAsync(result, mediaStore, preset, task, input.FileNamesJson(), eventToken);
            var resultEvent = BuildResultEvent(result, saved, taskKind, task, server.Name, coldStart, loadMs, sw.Elapsed.TotalMilliseconds);
            await Send("result", resultEvent);
            if (logId != Guid.Empty)
            {
                try
                {
                    await requestLogger.LogBackendResponseAsync(logId, RedactResult(result));
                    await requestLogger.LogCompletionAsync(logId, server, preset,
                        new RouteResponse { TotalLatencyMs = sw.Elapsed.TotalMilliseconds }, 200,
                        $"Playground audio {task} finished in {sw.Elapsed.TotalSeconds:F1}s", useStreaming, false);
                }
                catch { }
            }
        }
        catch (OperationCanceledException) when (eventToken.IsCancellationRequested)
        {
            // Client closed the request (or the keepalive write failed); backend work is cancelled.
            logger.LogInformation(
                "Playground audio run for preset {Preset} stopped after {Elapsed:F1}s: client disconnected.",
                preset.Name, sw.Elapsed.TotalSeconds);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Playground audio run failed for preset {Preset}", preset.Name);
            var message = ex is HttpRequestException or InvalidOperationException ? ex.Message : BackendErrorClassifier.ToClientMessage(ex);
            if (logId != Guid.Empty) { try { await requestLogger.LogErrorAsync(logId, message, 502); } catch { } }
            try { await Send("error", new { message }); } catch { }
        }
        finally
        {
            eventCts.Cancel();
            try { await keepAliveTask; } catch { }
        }
    }

    private sealed record SavedMediaResult(
        List<SavedAudioOutput> Outputs,
        List<SavedArtifact> Artifacts)
    {
        public SavedAudioOutput? Primary => Outputs.FirstOrDefault();
    }

    private sealed record SavedAudioOutput(string? Label, string MediaId, string Url, string DownloadUrl, string Mime, long Bytes, int? SampleRate, int? Channels);

    private sealed record SavedArtifact(string Id, string Kind, JsonNode? Meta, string? MediaId, string? Url, string? DownloadUrl,
        string? Mime, long Bytes, string? Preview, string? Error);

    private static async Task<SavedMediaResult> SaveResultMediaAsync(
        JsonObject result, PlaygroundMediaStore store, ModelPreset preset, string task,
        string? attachmentsJson, CancellationToken ct)
    {
        var outputs = new List<SavedAudioOutput>();
        var baseMeta = new Dictionary<string, string>
        {
            ["preset"] = preset.Name,
            ["presetId"] = preset.Id.ToString(),
            ["task"] = task,
            ["modality"] = "audio",
        };
        if (!string.IsNullOrWhiteSpace(attachmentsJson)) baseMeta["attachments"] = attachmentsJson;

        async Task SaveAudio(string? label, string? base64OrDataUri, int? sampleRate, int? channels)
        {
            if (string.IsNullOrWhiteSpace(base64OrDataUri)) return;
            byte[] bytes;
            try { bytes = DecodeBase64Payload(base64OrDataUri); }
            catch (FormatException) { return; }
            if (bytes.Length == 0) return;
            var (extension, mime) = DetectAudioFormat(bytes);
            var meta = new Dictionary<string, string>(baseMeta);
            if (label is not null) meta["label"] = label;
            if (sampleRate is not null) meta["sampleRate"] = sampleRate.Value.ToString();
            if (channels is not null) meta["channels"] = channels.Value.ToString();
            var id = await store.SaveAsync(bytes, extension, mime, "playground" + extension, meta, ct);
            outputs.Add(new SavedAudioOutput(label, id, $"/api/playground/media/{id}", $"/api/playground/media/{id}?download=1", mime, bytes.LongLength, sampleRate, channels));
        }

        if (result["audio"] is JsonValue audioVal && audioVal.TryGetValue<string>(out var audio))
            await SaveAudio(null, audio, IntOf(result["sample_rate"]), IntOf(result["channels"]));

        foreach (var key in new[] { "named_audio_outputs", "outputs" })
        {
            if (result[key] is not JsonArray arr) continue;
            foreach (var item in arr.OfType<JsonObject>())
            {
                var label = item["id"]?.GetValue<string>() ?? item["name"]?.GetValue<string>() ?? item["label"]?.GetValue<string>();
                var data = item["audio"]?.GetValue<string>() ?? item["data"]?.GetValue<string>();
                await SaveAudio(label, data, IntOf(item["sample_rate"]), IntOf(item["channels"]));
            }
        }

        var artifacts = new List<SavedArtifact>();
        if (result["artifacts"] is JsonArray artifactsArray)
        {
            foreach (var item in artifactsArray.OfType<JsonObject>())
            {
                var id = item["id"]?.GetValue<string>() ?? item["kind"]?.GetValue<string>() ?? "artifact";
                var kind = item["kind"]?.GetValue<string>() ?? "";
                var meta = item["meta"]?.DeepClone();
                var payload = item["payload"]?.GetValue<string>();
                string? mediaId = null, url = null, downloadUrl = null, mime = null, preview = null, error = null;
                long bytes = 0;
                if (!string.IsNullOrWhiteSpace(payload))
                {
                    try
                    {
                        var decoded = DecodeBase64Payload(payload);
                        bytes = decoded.LongLength;
                        var (ext, artifactMime, text) = DetectArtifactFormat(decoded, id, kind);
                        var artifactMeta = new Dictionary<string, string>(baseMeta)
                        {
                            ["artifactId"] = id,
                            ["artifactKind"] = kind,
                        };
                        mediaId = await store.SaveAsync(decoded, ext, artifactMime, $"{SafeFileStem(id)}{ext}", artifactMeta, ct);
                        url = $"/api/playground/media/{mediaId}";
                        downloadUrl = $"/api/playground/media/{mediaId}?download=1";
                        mime = artifactMime;
                        if (text is not null && text.Length <= 100_000) preview = text;
                    }
                    catch (Exception ex) when (ex is FormatException or InvalidOperationException)
                    {
                        error = ex.Message;
                    }
                }
                artifacts.Add(new SavedArtifact(id, kind, meta, mediaId, url, downloadUrl, mime, bytes,
                    preview, error));
            }
        }
        return new SavedMediaResult(outputs, artifacts);
    }

    private static int? IntOf(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<int>(out var i)) return i;
            if (value.TryGetValue<double>(out var d)) return (int)Math.Round(d);
        }
        return null;
    }

    private static string SafeFileStem(string value)
    {
        var chars = value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray();
        var stem = new string(chars).Trim('_');
        return string.IsNullOrEmpty(stem) ? "artifact" : stem[..Math.Min(stem.Length, 80)];
    }

    private static byte[] DecodeBase64Payload(string value)
    {
        var comma = value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? value.IndexOf(',') : -1;
        var payload = comma >= 0 ? value[(comma + 1)..] : value;
        return Convert.FromBase64String(payload);
    }

    private static (string Extension, string Mime) DetectAudioFormat(byte[] bytes)
    {
        if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F' &&
            bytes[8] == 'W' && bytes[9] == 'A' && bytes[10] == 'V' && bytes[11] == 'E')
            return (".wav", "audio/wav");
        if (bytes.Length >= 4 && bytes[0] == 'f' && bytes[1] == 'L' && bytes[2] == 'a' && bytes[3] == 'C')
            return (".flac", "audio/flac");
        if (bytes.Length >= 4 && bytes[0] == 'O' && bytes[1] == 'g' && bytes[2] == 'g' && bytes[3] == 'S')
            return (".ogg", "audio/ogg");
        if (bytes.Length >= 8 && bytes[4] == 'f' && bytes[5] == 't' && bytes[6] == 'y' && bytes[7] == 'p')
            return (".m4a", "audio/mp4");
        if (bytes.Length >= 2 && ((bytes[0] == 0x49 && bytes[1] == 0x44) || (bytes[0] == 0xFF && (bytes[1] & 0xE0) == 0xE0)))
            return (".mp3", "audio/mpeg");
        return (".wav", "audio/wav");
    }

    private static (string Extension, string Mime, string? Text) DetectArtifactFormat(byte[] bytes, string id, string kind)
    {
        var lower = (id + " " + kind).ToLowerInvariant();
        if (bytes.Length >= 4 && bytes[0] == 'M' && bytes[1] == 'T' && bytes[2] == 'h' && bytes[3] == 'd')
            return (".mid", "audio/midi", null);

        string? text = null;
        try
        {
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            var candidate = utf8.GetString(bytes);
            if (!candidate.Any(c => c < 0x09 || (c > 0x0D && c < 0x20))) text = candidate;
        }
        catch (DecoderFallbackException) { }

        if (text is not null)
        {
            var trimmed = text.TrimStart();
            if (lower.Contains("abc") || lower.Contains("score") || trimmed.StartsWith("X:", StringComparison.Ordinal))
                return (".abc", "text/vnd.abc; charset=utf-8", text);
            if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
            {
                try { using var _ = JsonDocument.Parse(text); return (".json", "application/json; charset=utf-8", text); }
                catch (JsonException) { }
            }
            return (".txt", "text/plain; charset=utf-8", text);
        }
        return (".bin", "application/octet-stream", null);
    }

    private static object BuildResultEvent(JsonObject result, SavedMediaResult saved, AudioTaskKind kind, string task,
        string server, bool coldStart, double loadMs, double totalMs)
    {
        var primary = saved.Primary;
        var abcs = saved.Artifacts.Where(a => a.MediaId is not null &&
            (a.Mime?.Contains("abc", StringComparison.OrdinalIgnoreCase) == true || a.Id.Contains("score", StringComparison.OrdinalIgnoreCase) || a.Kind.Contains("abc", StringComparison.OrdinalIgnoreCase))).ToList();
        var firstScore = abcs.FirstOrDefault();
        return new
        {
            kind = kind.ToString(),
            task,
            server,
            mediaId = primary?.MediaId,
            url = primary?.Url,
            downloadUrl = primary?.DownloadUrl,
            mime = primary?.Mime,
            sampleRate = primary?.SampleRate ?? IntOf(result["sample_rate"]),
            channels = primary?.Channels ?? IntOf(result["channels"]),
            media = saved.Outputs.Select(o => new
            {
                label = o.Label, mediaId = o.MediaId, url = o.Url, downloadUrl = o.DownloadUrl,
                mime = o.Mime, bytes = o.Bytes, sampleRate = o.SampleRate, channels = o.Channels,
            }),
            text = result["text"]?.GetValue<string>(),
            language = result["language"]?.GetValue<string>(),
            timing = result["timing"]?.DeepClone(),
            words = result["words"]?.DeepClone(),
            segments = result["segments"]?.DeepClone(),
            speakerTurns = (result["speaker_turns"] ?? result["speakerTurns"])?.DeepClone(),
            artifacts = saved.Artifacts.Select(a => new
            {
                id = a.Id, kind = a.Kind, meta = a.Meta, mediaId = a.MediaId, url = a.Url,
                downloadUrl = a.DownloadUrl, mime = a.Mime, bytes = a.Bytes, preview = a.Preview, error = a.Error,
            }),
            score = firstScore is null ? null : new
            {
                id = firstScore.Id, kind = firstScore.Kind, mediaId = firstScore.MediaId, url = firstScore.Url,
                downloadUrl = firstScore.DownloadUrl, preview = firstScore.Preview,
            },
            customSchemaOutput = result["custom_schema_output"]?.DeepClone(),
            coldStart,
            loadMs,
            totalMs,
        };
    }

    private static async Task SendErrorAsync(IApiRequestLogger logger, Guid logId, string message, int status)
    {
        if (logId != Guid.Empty) { try { await logger.LogErrorAsync(logId, message, status); } catch { } }
    }

    private static int BackendPolicyResolve(GatewaySettings settings, ModelPreset preset) =>
        BackendTimeoutPolicy.Resolve(settings.BackendTimeoutSeconds, [preset]);

    private static JsonObject BuildTaskRequest(AudioRunInput input, string task, string family)
    {
        var req = new JsonObject();
        var yue2 = string.Equals(family, "yue2", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(input.Text) && !yue2)
            req["text"] = input.Text.Trim();

        var options = input.Options is not null
            ? JsonSerializer.SerializeToNode(input.Options) as JsonObject ?? new JsonObject()
            : new JsonObject();
        // YuE2 takes its style prompt as the `style` option (the Playground description field);
        // lyrics arrive as options.lyrics below.
        if (yue2 && !string.IsNullOrWhiteSpace(input.Text) && options["style"] is null)
            options["style"] = input.Text.Trim();
        if (!string.IsNullOrWhiteSpace(input.Lyrics) && options["lyrics"] is null)
            options["lyrics"] = input.Lyrics;
        if (!string.IsNullOrWhiteSpace(input.Language) && options["language"] is null)
            options["language"] = input.Language.Trim();
        if (!string.IsNullOrWhiteSpace(input.ScoreAbc) && options["abc"] is null)
            options["abc"] = input.ScoreAbc;
        if (!string.IsNullOrWhiteSpace(input.AudioBase64))
            req["audio_base64"] = StripDataUri(input.AudioBase64);
        if (!string.IsNullOrWhiteSpace(input.VoiceRefBase64))
        {
            req["voice_ref"] = new JsonObject
            {
                ["type"] = "base64",
                ["data"] = StripDataUri(input.VoiceRefBase64),
            };
        }
        if (!string.IsNullOrWhiteSpace(input.ReferenceText))
            req["reference_text"] = input.ReferenceText.Trim();
        if (!string.IsNullOrWhiteSpace(input.VoiceId))
            req["voice_id"] = input.VoiceId.Trim();
        if (options.Count > 0)
            req["options"] = options;
        return req;
    }

    private static string StripDataUri(string value)
    {
        if (!value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return value;
        var comma = value.IndexOf(',');
        return comma >= 0 ? value[(comma + 1)..] : value;
    }

    private static string RedactRequest(JsonObject node)
    {
        var copy = (JsonObject)node.DeepClone();
        CopyRedacted(copy);
        return copy.ToJsonString();
    }

    private static string RedactResult(JsonObject node)
    {
        var copy = (JsonObject)node.DeepClone();
        CopyRedacted(copy);
        return copy.ToJsonString();
    }

    private static void CopyRedacted(JsonObject copy)
    {
        foreach (var key in new[] { "audio", "audio_base64", "lyrics", "text", "prompt", "input" })
        {
            if (copy[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 200)
                copy[key] = s[..200] + $"… <{s.Length} chars>";
        }
        if (copy["request"] is JsonObject req)
        {
            foreach (var key in new[] { "audio", "audio_base64", "voice_ref", "lyrics", "text" })
            {
                if (req[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 200)
                    req[key] = $"<{s.Length} chars omitted>";
                else if (req[key] is JsonObject vr && vr["data"] is JsonValue dv && dv.TryGetValue<string>(out var data) && data.Length > 200)
                    vr["data"] = $"<{data.Length} chars omitted>";
            }
        }
        if (copy["artifacts"] is JsonArray arr)
            foreach (var item in arr.OfType<JsonObject>())
                if (item["payload"] is JsonValue pv && pv.TryGetValue<string>(out var p) && p.Length > 200)
                    item["payload"] = $"<{p.Length} chars omitted>";
        if (copy["named_audio_outputs"] is JsonArray named)
            foreach (var item in named.OfType<JsonObject>())
                if (item["audio"] is JsonValue av && av.TryGetValue<string>(out var a) && a.Length > 200)
                    item["audio"] = $"<{a.Length} chars omitted>";
        foreach (var key in new[] { "voiceRef", "audio", "scoreAbc" })
            if (copy[key] is JsonValue v2 && v2.TryGetValue<string>(out var s2) && s2.Length > 200)
                copy[key] = $"<{s2.Length} chars omitted>";
    }

    private static async Task<AudioRunInput?> ParseInputAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(ct);
            var presetRaw = form["presetId"].FirstOrDefault() ?? form["model"].FirstOrDefault();
            if (!Guid.TryParse(presetRaw, out var presetId)) return null;
            AudioRunInput? payload = null;
            if (form["payload"].FirstOrDefault() is { Length: > 0 } payloadJson)
            {
                payload = JsonSerializer.Deserialize<AudioRunInput>(payloadJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                payload ??= new AudioRunInput();
            }
            var input = payload ?? new AudioRunInput();
            input.PresetId = presetId;
            input.Text ??= form["text"].FirstOrDefault();
            input.Lyrics ??= form["lyrics"].FirstOrDefault();
            input.Language ??= form["language"].FirstOrDefault();
            input.ReferenceText ??= form["referenceText"].FirstOrDefault();
            input.VoiceId ??= form["voiceId"].FirstOrDefault();
            input.ScoreAbc ??= form["scoreAbc"].FirstOrDefault();
            if (input.Options is null && form["options"].FirstOrDefault() is { Length: > 0 } optionsJson)
            {
                try
                {
                    input.Options = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(optionsJson,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web));
                }
                catch (JsonException) { throw new InvalidOperationException("Invalid options JSON."); }
            }
            var audioFile = form.Files.GetFile("audio") ?? form.Files.GetFile("file");
            if (audioFile is not null)
            {
                if (audioFile.Length <= 0 || audioFile.Length > PlaygroundMediaStore.MaxUploadBytes)
                    throw new InvalidOperationException("Audio upload is empty or too large (max 256 MB).");
                using var ms = new MemoryStream();
                await audioFile.CopyToAsync(ms, ct);
                input.AudioBase64 = Convert.ToBase64String(ms.ToArray());
                input.AudioFileName = audioFile.FileName;
            }
            var voiceFile = form.Files.GetFile("voiceRef");
            if (voiceFile is not null)
            {
                if (voiceFile.Length <= 0)
                    throw new InvalidOperationException("Voice reference upload is empty.");
                if (voiceFile.Length > PlaygroundMediaStore.MaxInlineVoiceRefBytes)
                    throw new InvalidOperationException("Voice reference upload is too large (max 5 MB inline). Use a shorter clip or a mono WAV.");
                using var ms = new MemoryStream();
                await voiceFile.CopyToAsync(ms, ct);
                input.VoiceRefBase64 = Convert.ToBase64String(ms.ToArray());
                input.VoiceRefFileName = voiceFile.FileName;
            }
            var scoreFile = form.Files.GetFile("score");
            if (scoreFile is not null)
            {
                if (scoreFile.Length > 2 * 1024 * 1024)
                    throw new InvalidOperationException("ABC score is too large (max 2 MB).");
                await using var scoreStream = scoreFile.OpenReadStream();
                using var reader = new StreamReader(scoreStream, Encoding.UTF8);
                input.ScoreAbc = await reader.ReadToEndAsync(ct);
            }
            return input;
        }
        using var sr = new StreamReader(request.Body, Encoding.UTF8);
        var raw = await sr.ReadToEndAsync(ct);
        return string.IsNullOrWhiteSpace(raw) ? null
            : JsonSerializer.Deserialize<AudioRunInput>(raw, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private static async Task<(System.Net.HttpStatusCode Status, string Body)> SendJsonAsync(
        AudioCppProvider provider, HttpMethod method, string path, string? json, CancellationToken ct)
    {
        using var response = await provider.SendBackendAsync(method, path,
            json is null ? null : new StringContent(json, Encoding.UTF8, "application/json"),
            HttpCompletionOption.ResponseContentRead, ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    private static async Task<RouteDecision> AcquireServerAsync(
        ModelPreset preset, IServiceScopeFactory scopeFactory, IServerManager serverManager,
        Func<string, object, Task> send, CancellationToken ct)
    {
        var routeRequest = new RouteRequest { ModelName = preset.Name, PresetId = preset.Id, Modality = EngineModality.Audio };
        string? lastPhase = null;
        for (var attempt = 0; ; attempt++)
        {
            using (var scope = scopeFactory.CreateScope())
            {
                var routing = scope.ServiceProvider.GetRequiredService<IRoutingEngine>();
                if (await routing.RouteAsync(routeRequest, ct) is { } decision)
                    return decision;
            }
            var server = serverManager.GetAllInstances().FirstOrDefault(s => s.Id == preset.ServerInstanceId);
            if (server is { Status: ServerStatus.Error } && attempt > 0)
                throw new InvalidOperationException(server.LastErrorMessage ?? $"{server.Name} failed to start — check its logs on the Servers page.");
            var phase = server is { Status: ServerStatus.Running } && server.ActivePresetId == preset.Id ? "waiting" : "loading";
            if (phase != lastPhase)
            {
                await send("status", new { phase, server = server?.Name });
                lastPhase = phase;
            }
            await Task.Delay(RouteRetryInterval, ct);
        }
    }

    public sealed class AudioRunInput
    {
        public Guid PresetId { get; set; }
        public string? Text { get; set; }
        public string? Lyrics { get; set; }
        public Dictionary<string, JsonElement>? Options { get; set; }
        public string? AudioBase64 { get; set; }
        public string? AudioFileName { get; set; }
        public string? VoiceRefBase64 { get; set; }
        public string? VoiceRefFileName { get; set; }
        public string? ReferenceText { get; set; }
        public string? VoiceId { get; set; }
        public string? Language { get; set; }
        public string? ScoreAbc { get; set; }

        public string? FileNamesJson()
        {
            var names = new List<object>();
            if (!string.IsNullOrWhiteSpace(AudioFileName))
                names.Add(new { kind = "audio", name = AudioFileName });
            if (!string.IsNullOrWhiteSpace(VoiceRefFileName))
                names.Add(new { kind = "voiceRef", name = VoiceRefFileName });
            return names.Count == 0 ? null : JsonSerializer.Serialize(names);
        }
    }
}
