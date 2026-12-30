using System.Globalization;
using System.Security.Cryptography;
using System.Text;

using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;
using LR.Core.Services.EngineBuilds;
using LR.Application.Pages.Features.Presets;

namespace LR.Application.Pages.Api;

/// <summary>
/// Admin-side endpoints backing the Playground page. These live under /api/playground (not /v1),
/// so they're served on the admin port even when <see cref="GatewaySettings.RoutingPort"/> splits
/// the routing API off onto its own listener, and they aren't behind <see cref="ApiKeyAuthFilter"/> —
/// the dashboard itself is the trust boundary, same as every other admin page.
/// </summary>
public static class PlaygroundEndpoints
{
    public static IEndpointRouteBuilder MapPlaygroundEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/playground");

        // All Playground-capable presets (chat/vision, audio, image/video), plus loaded state,
        // capabilities and the most recently active preset for automatic selection.
        group.MapGet("/presets", async (IPresetManager presetManager, IServerManager serverManager, IEngineCatalog engines,
            IChatTemplateVariableExtractor templateVariableExtractor, IServerConcurrencyLimiter limiter, LRDbContext db) =>
        {
            var servers = serverManager.GetAllInstances().ToDictionary(s => s.Id);
            var presets = presetManager.GetAllPresets();
            var activity = new Dictionary<Guid, DateTimeOffset>();

            var runActivity = await db.PlaygroundRuns.AsNoTracking()
                .Where(r => r.PresetId != null)
                .OrderByDescending(r => r.Timestamp)
                .Take(1000)
                .Select(r => new { r.PresetId, r.Timestamp })
                .ToListAsync();
            foreach (var r in runActivity)
                if (r.PresetId is { } id && (!activity.TryGetValue(id, out var old) || r.Timestamp > old)) activity[id] = r.Timestamp;

            var logActivity = await db.ApiRequestLogs.AsNoTracking()
                .Where(l => l.PresetId != null)
                .OrderByDescending(l => l.Timestamp)
                .Take(2000)
                .Select(l => new { l.PresetId, l.Timestamp })
                .ToListAsync();
            foreach (var l in logActivity)
                if (l.PresetId is { } id && (!activity.TryGetValue(id, out var old) || l.Timestamp > old)) activity[id] = l.Timestamp;

            foreach (var server in servers.Values.Where(s => s.IsEnabled && s.ActivePresetId is not null))
            {
                if (limiter.LastActivity(server.Id) is { } touched && server.ActivePresetId is { } id &&
                    (!activity.TryGetValue(id, out var old) || touched > old))
                    activity[id] = touched;
            }

            var rows = new List<object>();
            DateTimeOffset? latest = null;
            var listed = new List<(ModelPreset Preset, ServerInstance Server, EngineModality Modality, DateTimeOffset? LastActive)>();
            foreach (var p in presets.Where(p => p.IsModelAvailable))
            {
                if (!servers.TryGetValue(p.ServerInstanceId, out var server) || !server.IsEnabled) continue;
                var modality = engines.ModalityOf(server.Engine);
                if (modality == EngineModality.Text && ModelKindClassifier.IsDecisionOnly(p.GgufDecisionType)) continue;
                DateTimeOffset? last = activity.TryGetValue(p.Id, out var t) ? t : null;
                if (last is { } ts && (latest is null || ts > latest)) latest = ts;
                listed.Add((p, server, modality, last));
            }

            foreach (var (p, server, modality, last) in listed.OrderBy(x => x.Preset.Name, StringComparer.OrdinalIgnoreCase))
            {
                var audioTask = modality == EngineModality.Audio ? AudioPresetSettings.TaskOf(p) ?? "" : null;
                var audioKind = modality == EngineModality.Audio ? AudioPresetSettings.KindOfTask(audioTask).ToString() : null;
                var vision = !string.IsNullOrEmpty(p.Mmproj) || !string.IsNullOrEmpty(p.MmprojUrl);
                string[] inputs = modality switch
                {
                    EngineModality.Audio => audioKind switch
                    {
                        nameof(AudioTaskKind.Speech) => audioTask == "clon" ? ["text", "audio"] : ["text"],
                        nameof(AudioTaskKind.Music) => ["text"],
                        nameof(AudioTaskKind.Transcription) => ["audio"],
                        _ => ["audio", "text"],
                    },
                    EngineModality.Image => ["text", "image"],
                    _ => vision ? ["text", "image"] : ["text"],
                };
                string[] outputs = modality switch
                {
                    EngineModality.Audio => audioKind == nameof(AudioTaskKind.Transcription) ? ["text"] : ["audio", "text"],
                    EngineModality.Image => ["image", "video"],
                    _ => ["text"],
                };
                rows.Add(new
                {
                    id = p.Id,
                    name = p.Name,
                    serverName = server.Name,
                    serverStatus = server.Status.ToString(),
                    loaded = server is { Status: ServerStatus.Running } && server.ActivePresetId == p.Id,
                    engine = server.Engine.ToString(),
                    modality = modality.ToString().ToLowerInvariant(),
                    task = modality == EngineModality.Audio ? audioTask : modality == EngineModality.Image ? "image" : "chat",
                    audioKind,
                    family = modality == EngineModality.Audio ? AudioPresetSettings.FamilyOf(p) : null,
                    audioMode = modality == EngineModality.Audio ? AudioPresetSettings.ModeOf(p) : null,
                    modes = modality == EngineModality.Audio
                        ? new[] { AudioPresetSettings.ModeOf(p) }
                        : modality == EngineModality.Image ? new[] { "image", "video" } : new[] { "chat" },
                    inputs,
                    outputs,
                    supportsVision = vision,
                    supportsAudioInput = modality == EngineModality.Audio && inputs.Contains("audio"),
                    supportsStreaming = modality == EngineModality.Audio && AudioPresetSettings.ModeOf(p) == "streaming",
                    contextSize = p.ServedContextSize(serverManager) ?? p.GgufContextLength,
                    parameterSize = p.GgufParameterSize,
                    quantization = p.GgufQuantizationLevel,
                    lastActiveAt = last?.UtcDateTime.ToString("O"),
                    isLastActive = last is not null && last == latest,
                    defaults = new Dictionary<string, object?>
                    {
                        ["temperature"] = p.Temperature,
                        ["top_p"] = p.TopP,
                        ["top_k"] = p.TopK,
                        ["min_p"] = p.MinP,
                        ["max_tokens"] = p.PredictN,
                        ["seed"] = p.Seed,
                        ["reasoning_effort"] = p.ReasoningEffort,
                    },
                    audio = modality == EngineModality.Audio ? new
                    {
                        family = AudioPresetSettings.FamilyOf(p),
                        task = audioTask,
                        mode = AudioPresetSettings.ModeOf(p),
                        sessionOptions = AudioPresetSettings.SessionOptionsOf(p),
                        requestOptions = AudioPresetSettings.RequestOptionsOf(p),
                        engineSettings = p.EngineSettings,
                    } : null,
                    image = modality == EngineModality.Image ? new
                    {
                        defaults = new Dictionary<string, string?>
                        {
                            ["width"] = Setting(p, StableDiffusionPresetSettings.Width),
                            ["height"] = Setting(p, StableDiffusionPresetSettings.Height),
                            ["sample_steps"] = Setting(p, StableDiffusionPresetSettings.Steps),
                            ["txt_cfg"] = Setting(p, StableDiffusionPresetSettings.CfgScale),
                            ["distilled_guidance"] = Setting(p, StableDiffusionPresetSettings.Guidance),
                            ["sample_method"] = Setting(p, StableDiffusionPresetSettings.SamplingMethod),
                            ["scheduler"] = Setting(p, StableDiffusionPresetSettings.Scheduler),
                            ["seed"] = Setting(p, StableDiffusionPresetSettings.Seed),
                            ["negative_prompt"] = Setting(p, StableDiffusionPresetSettings.NegativePrompt),
                        },
                    } : null,
                    reasoningEffortOptions = ReasoningCapabilityDetector.SupportsReasoningEffort(p.GgufChatTemplate, templateVariableExtractor)
                        ? ReasoningCapabilityDetector.GetReasoningEffortOptions(p.GgufChatTemplate, templateVariableExtractor)
                        : null,
                });
            }
            return Results.Json(rows);
        });

        // Chat goes through the exact same pipeline as /v1/chat/completions (routing, model
        // auto-start, stats, request log), so what's measured here is what API clients get.
        group.MapPost("/chat", (OpenAiHandler handler, HttpRequest httpRequest, HttpResponse httpResponse, CancellationToken ct) =>
            handler.HandleChatCompletionAsync(httpRequest, httpResponse, ct));

        group.MapPost("/runs", async (PlaygroundRunInput input, LRDbContext db) =>
        {
            var preset = await db.ModelPresets.AsNoTracking()
                .Include(p => p.ServerInstance)
                .FirstOrDefaultAsync(p => p.Id == input.PresetId);
            if (preset is null)
                return Results.NotFound(new { error = "Preset not found." });

            var run = new PlaygroundRun
            {
                PresetId = preset.Id,
                PresetName = preset.Name,
                ServerName = preset.ServerInstance?.Name,
                Engine = preset.ServerInstance?.Engine,
                ModelFile = string.IsNullOrEmpty(preset.ModelPath) ? null : Path.GetFileName(preset.ModelPath),
                RequestParams = input.RequestParams,
                Label = string.IsNullOrWhiteSpace(input.Label) ? null : input.Label.Trim(),
                SessionId = input.SessionId,
                ColdStart = input.ColdStart,
                MessageCount = input.MessageCount,
                Prompt = input.Prompt,
                Response = input.Response,
                Reasoning = string.IsNullOrEmpty(input.Reasoning) ? null : input.Reasoning,
                FinishReason = input.FinishReason,
                Error = input.Error,
                TimeToFirstTokenMs = input.TimeToFirstTokenMs,
                TotalMs = input.TotalMs,
                PromptTokens = input.PromptTokens,
                CachedTokens = input.CachedTokens,
                CompletionTokens = input.CompletionTokens,
                PromptMs = input.PromptMs,
                PromptTokensPerSec = input.PromptTokensPerSec,
                GenerationMs = input.GenerationMs,
                GenTokensPerSec = input.GenTokensPerSec,
                DraftAccepted = input.DraftAccepted,
                DraftGenerated = input.DraftGenerated,
                Modality = input.Modality,
                Task = input.Task,
                MediaId = input.MediaId,
                MediaMime = input.MediaMime,
                MediaDurationMs = input.MediaDurationMs,
                Attachments = input.Attachments,
            };

            if (!string.IsNullOrEmpty(preset.ModelPath))
            {
                run.SettingsSnapshot = PresetPreview.Build(preset, preset.ServerInstance?.Engine ?? ServerEngine.LlamaCpp).CommandLine;
                run.SettingsHash = HashSettings(run.SettingsSnapshot);
            }

            db.PlaygroundRuns.Add(run);
            await db.SaveChangesAsync();

            return Results.Json(new { id = run.Id, settingsHash = run.SettingsHash });
        });

        // Image and video presets (the Generate page).
        group.MapPlaygroundGenerationEndpoints();

        // Audio.cpp Playground endpoints (capabilities, voices, audio run SSE, media store).
        group.MapPlaygroundAudioEndpoints();

        // Decision presets (the Decide page), plus whether each one's model is loaded right now.
        group.MapGet("/decision/presets", (IPresetManager presetManager, IServerManager serverManager, IEngineCatalog engines) =>
        {
            var servers = serverManager.GetAllInstances().ToDictionary(s => s.Id);
            var presets = presetManager.GetAllPresets()
                .ForDecisions(servers.Values, engines)
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(p =>
                {
                    servers.TryGetValue(p.ServerInstanceId, out var server);
                    return new
                    {
                        id = p.Id,
                        name = p.Name,
                        serverName = server?.Name,
                        serverStatus = server?.Status.ToString(),
                        loaded = server is { Status: ServerStatus.Running } && server.ActivePresetId == p.Id,
                        decisionType = p.GgufDecisionType,
                        parameterSize = p.GgufParameterSize,
                        quantization = p.GgufQuantizationLevel,
                        // Image input needs the model's projector (--mmproj).
                        vision = !string.IsNullOrEmpty(p.Mmproj) || !string.IsNullOrEmpty(p.MmprojUrl),
                    };
                });
            return Results.Json(presets);
        });

        // Decisions go through the same pipeline as /v1/systemone (routing, model auto-start,
        // request log), like chat does through /v1/chat/completions.
        group.MapPost("/decide", (SystemOneGateway systemOne, HttpRequest httpRequest, CancellationToken ct) =>
            systemOne.HandleAsync(httpRequest, ct));

        group.MapPost("/runs/delete", async (DeleteRunsInput input, LRDbContext db) =>
        {
            var deleted = await db.PlaygroundRuns.Where(r => input.Ids.Contains(r.Id)).ExecuteDeleteAsync();
            return Results.Json(new { deleted });
        });

        group.MapGet("/runs/export", async (string? preset, string? label, LRDbContext db) =>
        {
            var runs = await FilterRuns(db.PlaygroundRuns.AsNoTracking(), preset, label)
                .OrderBy(r => r.Timestamp)
                .ToListAsync();

            return Results.File(Encoding.UTF8.GetBytes(BuildCsv(runs)), "text/csv",
                $"playground-runs-{DateTime.UtcNow:yyyyMMdd-HHmmss}.csv");
        });

        return app;
    }

    /// <summary>
    /// Shared filter for the history page and the CSV export, so an export always contains
    /// exactly the rows the page was showing. Filters on the preset *name* recorded with the run
    /// (not its id), so runs for a since-deleted preset stay filterable.
    /// </summary>
    public static IQueryable<PlaygroundRun> FilterRuns(IQueryable<PlaygroundRun> query, string? preset, string? label)
    {
        if (!string.IsNullOrWhiteSpace(preset))
            query = query.Where(r => r.PresetName == preset);
        if (!string.IsNullOrWhiteSpace(label))
            query = query.Where(r => r.Label == label);
        return query;
    }

    private static string HashSettings(string snapshot)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(snapshot));
        return Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    private static string BuildCsv(IEnumerable<PlaygroundRun> runs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("timestamp,preset,server,engine,model_file,settings_hash,label,session_id,modality,task,media_id,media_mime,media_duration_ms,cold_start,message_count," +
                      "ttft_ms,total_ms,prompt_tokens,cached_tokens,completion_tokens,prompt_ms,prompt_tps,generation_ms,gen_tps," +
                      "draft_accepted,draft_generated,finish_reason,error,request_params,settings,prompt");

        foreach (var r in runs)
        {
            string[] fields =
            [
                r.Timestamp.UtcDateTime.ToString("O"), r.PresetName, r.ServerName ?? "", r.Engine?.ToString() ?? "",
                r.ModelFile ?? "", r.SettingsHash ?? "", r.Label ?? "", r.SessionId.ToString(), r.Modality ?? "", r.Task ?? "",
                r.MediaId ?? "", r.MediaMime ?? "", Num(r.MediaDurationMs), r.ColdStart ? "true" : "false",
                Num(r.MessageCount), Num(r.TimeToFirstTokenMs), Num(r.TotalMs), Num(r.PromptTokens), Num(r.CachedTokens),
                Num(r.CompletionTokens), Num(r.PromptMs), Num(r.PromptTokensPerSec), Num(r.GenerationMs), Num(r.GenTokensPerSec),
                Num(r.DraftAccepted), Num(r.DraftGenerated), r.FinishReason ?? "", r.Error ?? "", r.RequestParams ?? "",
                r.SettingsSnapshot ?? "", r.Prompt ?? "",
            ];
            sb.AppendLine(string.Join(',', fields.Select(Csv)));
        }

        return sb.ToString();

        static string Num(IFormattable? value) =>
            value?.ToString(null, CultureInfo.InvariantCulture) ?? "";

        static string Csv(string value) =>
            value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }

    private static string? Setting(ModelPreset preset, string key) =>
        preset.EngineSettings.GetValueOrDefault(key) is { Length: > 0 } value ? value : null;

    public sealed record DeleteRunsInput(List<Guid> Ids);

    public sealed record PlaygroundRunInput
    {
        public Guid PresetId { get; init; }
        public Guid SessionId { get; init; }
        public string? Label { get; init; }
        public bool ColdStart { get; init; }
        public int MessageCount { get; init; }
        public string? RequestParams { get; init; }
        public string? Prompt { get; init; }
        public string? Response { get; init; }
        public string? Reasoning { get; init; }
        public string? FinishReason { get; init; }
        public string? Error { get; init; }
        public double? TimeToFirstTokenMs { get; init; }
        public double? TotalMs { get; init; }
        public int PromptTokens { get; init; }
        public int? CachedTokens { get; init; }
        public int CompletionTokens { get; init; }
        public double? PromptMs { get; init; }
        public double? PromptTokensPerSec { get; init; }
        public double? GenerationMs { get; init; }
        public double? GenTokensPerSec { get; init; }
        public int? DraftAccepted { get; init; }
        public int? DraftGenerated { get; init; }
        public string? Modality { get; init; }
        public string? Task { get; init; }
        public string? MediaId { get; init; }
        public string? MediaMime { get; init; }
        public double? MediaDurationMs { get; init; }
        public string? Attachments { get; init; }
    }
}
