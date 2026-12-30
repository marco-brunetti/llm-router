using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using LR.Application.Services;
using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Models.Benchmarks;
using LR.Core.Services;

namespace LR.Application.Pages.Api;

/// <summary>
/// Admin-side JSON API for the file-based benchmark registry: quality cases, Playground run
/// promotion, blind A/B pairs, ratings, evaluation summaries and archived artifacts. Lives under
/// /api/benchmarks (not /v1) and has no API-key auth, like the other dashboard admin endpoints.
/// </summary>
public static class BenchmarkEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapBenchmarkEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/benchmarks");

        group.MapGet("/cases", GetCases);
        group.MapPost("/promote", PromoteAsync);
        group.MapGet("/evaluations/{evaluationId}/pairs", GetPairs);
        group.MapPost("/evaluations/{evaluationId}/ratings", AddRating);
        group.MapGet("/evaluations/{evaluationId}/summary", GetSummary);
        group.MapGet("/evaluations/{evaluationId}/artifacts/{sampleId}", GetArtifact);

        return app;
    }

    private static IResult GetCases(IBenchmarkRegistryService service) =>
        Json(service.GetCases());

    private static async Task<IResult> PromoteAsync(
        BenchmarkPromoteRequest? input,
        IBenchmarkRegistryService service,
        LRDbContext db,
        PlaygroundMediaStore mediaStore,
        CancellationToken ct)
    {
        if (input is null)
            return Error("Promotion body is required.");
        if (!service.IsAvailable)
            return Error(service.Warning ?? "Benchmark registry is unavailable.");
        if (!Guid.TryParse(input.RunId?.Trim(), out var runGuid))
            return Error("runId must be a valid Playground run id.");

        var run = await db.PlaygroundRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runGuid, ct);
        if (run is null)
            return Error("Playground run not found.");

        // Server-controlled fields come from the PlaygroundRuns row, never from the request body.
        input.RunId = run.Id.ToString();
        input.CaseId = input.CaseId?.Trim() ?? "";
        input.SubjectId = input.SubjectId?.Trim() ?? "";
        input.PresetName = run.PresetName;
        input.MediaId = run.MediaId;
        input.TotalMs = run.TotalMs;

        // Idempotent retry: an already-promoted run still succeeds after Playground media expires.
        var existing = service.FindPromotedSample(input.CaseId, input.RunId);
        if (existing is not null)
        {
            return Json(new
            {
                ok = true,
                sampleId = existing.SampleId,
                alreadyPromoted = true,
                message = existing.Message,
                artifactSha256 = existing.ArtifactSha256,
            });
        }

        if (string.IsNullOrWhiteSpace(run.MediaId))
            return Error("This Playground run has no generated media to promote.");

        var media = mediaStore.Get(run.MediaId);
        if (media is null)
            return Error("The Playground media for this run is missing or has expired.");

        var mime = !string.IsNullOrWhiteSpace(run.MediaMime) ? run.MediaMime! : media.Mime;
        int? durationMs = run.MediaDurationMs is { } rawDuration &&
                          double.IsFinite(rawDuration) &&
                          rawDuration >= 0 &&
                          rawDuration <= int.MaxValue
            ? (int)Math.Round(rawDuration)
            : null;

        var result = service.PromoteSample(
            input,
            media.Path,
            mime,
            size: null,
            durationMs: durationMs,
            sampleRate: null,
            channels: null,
            engineName: EngineName(run.Engine),
            serverName: run.ServerName,
            modelFile: run.ModelFile,
            settingsSnapshot: run.SettingsSnapshot,
            requestParams: run.RequestParams,
            prompt: run.Prompt,
            label: run.Label);

        if (!result.Ok)
            return Error(result.Message);

        return Json(new
        {
            ok = true,
            sampleId = result.SampleId,
            alreadyPromoted = result.AlreadyPromoted,
            message = result.Message,
            artifactSha256 = result.ArtifactSha256,
        });
    }

    private static IResult GetPairs(string evaluationId, string? rater, IBenchmarkRegistryService service)
    {
        if (!service.IsAvailable)
            return Error(service.Warning ?? "Benchmark registry is unavailable.");
        var normalizedRater = BenchmarkRegistryService.NormalizeRaterName(rater);
        if (string.IsNullOrEmpty(normalizedRater))
            return Error("rater is required.");

        var definition = service.GetEvaluationDefinition(evaluationId);
        if (definition is null)
            return Error($"Unknown quality evaluation '{evaluationId}'.");

        var pairs = service.GetPairs(evaluationId, normalizedRater);
        var ratedPairIds = service.GetRatedPairIds(evaluationId, normalizedRater);
        return Json(new
        {
            evaluation = new
            {
                id = definition.Id,
                title = definition.Title,
                description = definition.Description,
                protocol = definition.Protocol,
            },
            rater = normalizedRater,
            totalPairs = pairs.Count,
            ratedPairIds,
            pairs,
        });
    }

    private static IResult AddRating(string evaluationId, BenchmarkRatingRequest? request, IBenchmarkRegistryService service)
    {
        if (request is null)
            return Error("Rating body is required.");
        var result = service.AddRating(evaluationId, request);
        if (!result.Ok)
            return Error(result.Message);
        return Json(new
        {
            ok = true,
            ratingId = result.RatingId,
            message = result.Message,
        });
    }

    private static IResult GetSummary(string evaluationId, IBenchmarkRegistryService service)
    {
        if (!service.IsAvailable)
            return Error(service.Warning ?? "Benchmark registry is unavailable.");
        var definition = service.GetEvaluationDefinition(evaluationId);
        if (definition is null)
            return Error($"Unknown quality evaluation '{evaluationId}'.");

        var info = service.GetEvaluationInfo(evaluationId);
        var summary = info?.Summary ?? service.GetEvaluationSummary(evaluationId);
        if (summary is null)
            return Error($"Evaluation summary is unavailable for '{evaluationId}'.");

        return Json(new
        {
            evaluationId = definition.Id,
            title = definition.Title,
            sampleCount = info?.SampleCount ?? 0,
            pairCount = summary.PairCount,
            ratingCount = summary.RatingCount,
            raterCount = info?.RaterCount ?? 0,
            lastRatingUtc = info?.LastRatingUtc,
            criteria = summary.Criteria,
        });
    }

    private static IResult GetArtifact(string evaluationId, string sampleId, HttpContext http, IBenchmarkRegistryService service)
    {
        var artifact = service.GetArtifact(evaluationId, sampleId);
        if (artifact is null)
            return Error("Artifact not found.", StatusCodes.Status404NotFound);
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Results.File(artifact.FilePath, artifact.Mime, enableRangeProcessing: true);
    }

    private static string? EngineName(ServerEngine? engine) => engine switch
    {
        null => null,
        ServerEngine.LlamaCpp => "llama.cpp",
        ServerEngine.StableDiffusionCpp => "stable-diffusion.cpp",
        ServerEngine.Vllm => "vLLM",
        ServerEngine.TensorFold => "TensorFold",
        ServerEngine.Basalt => "Basalt",
        ServerEngine.AudioCpp => "audio.cpp",
        _ => engine.ToString(),
    };

    private static IResult Json(object? value) => Results.Json(value, JsonOptions);

    private static IResult Error(string message, int statusCode = StatusCodes.Status400BadRequest) =>
        Results.Json(new { error = message }, JsonOptions, statusCode: statusCode);
}
