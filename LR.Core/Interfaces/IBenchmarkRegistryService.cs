using LR.Core.Models.Benchmarks;

namespace LR.Core.Interfaces;

/// <summary>
/// Read/write facade over the file-based benchmark registry (profiles, cases, performance runs,
/// quality evaluation samples/ratings, archived artifacts). File-only and testable; Playground DB
/// and media store dependencies are resolved by the API endpoint facade.
/// </summary>
public interface IBenchmarkRegistryService
{
    string RootPath { get; }
    string ArtifactRoot { get; }
    bool IsAvailable { get; }
    string? Warning { get; }

    BenchmarkOverview GetOverview();
    IReadOnlyList<BenchmarkCaseInfo> GetCases();
    IReadOnlyList<BenchmarkProfileInfo> GetProfiles();
    BenchmarkProfileInfo? GetProfileForPreset(string? presetName);

    IReadOnlyList<BenchmarkPairInfo> GetPairs(string evaluationId, string rater);
    BenchmarkRatingResult AddRating(string evaluationId, BenchmarkRatingRequest request);
    BenchmarkEvaluationSummary? GetEvaluationSummary(string evaluationId);
    BenchmarkArtifactRef? GetArtifact(string evaluationId, string sampleId);

    BenchmarkPromoteResult? FindPromotedSample(string evaluationId, string runId);

    BenchmarkPromoteResult PromoteSample(
        BenchmarkPromoteRequest request,
        string mediaSourcePath,
        string originalMime,
        long? size,
        int? durationMs,
        int? sampleRate,
        int? channels,
        string? engineName,
        string? serverName,
        string? modelFile,
        string? settingsSnapshot,
        string? requestParams,
        string? prompt,
        string? label);

    // Additional helpers used by the minimal API endpoints.
    BenchmarkEvaluationDefinition? GetEvaluationDefinition(string evaluationId);
    BenchmarkEvaluationInfo? GetEvaluationInfo(string evaluationId);
    IReadOnlyList<string> GetRatedPairIds(string evaluationId, string rater);
}
