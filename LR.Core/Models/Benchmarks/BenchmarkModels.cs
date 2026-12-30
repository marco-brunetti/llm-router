namespace LR.Core.Models.Benchmarks;

/// <summary>
/// Overview of the file-based benchmark registry under <c>benchmarks/</c>. All JSON files in the
/// registry use snake_case keys; these DTOs are serialized with camelCase by the API layer.
/// </summary>
public sealed record BenchmarkOverview(
    bool Available,
    string? Warning,
    string RootPath,
    IReadOnlyList<BenchmarkProfileInfo> Profiles,
    IReadOnlyList<BenchmarkCaseInfo> Cases,
    IReadOnlyList<BenchmarkRunInfo> Runs,
    IReadOnlyList<BenchmarkEvaluationInfo> Evaluations);

public sealed record BenchmarkProfileInfo(
    string Id,
    string Title,
    string? License,
    string? CommercialUse,
    string? Status,
    string? Summary,
    IReadOnlyList<string> Models,
    IReadOnlyList<string> Presets,
    IReadOnlyList<string> Engines,
    IReadOnlyList<string> RecommendedFor,
    IReadOnlyList<string> AvoidFor,
    IReadOnlyList<string> KnownIssues,
    string? Notes,
    string? Updated,
    IReadOnlyList<string> EvaluationIds);

public sealed record BenchmarkCaseInfo(
    string Id,
    string Title,
    string Kind,
    string? Modality,
    string? Task,
    string? Description,
    IReadOnlyList<BenchmarkSubjectInfo> Subjects);

public sealed record BenchmarkSubjectInfo(string Id, string Label);

public sealed record BenchmarkRunInfo(
    string RunId,
    string Status,
    string CaseId,
    string ModelId,
    string Engine,
    string EngineVersion,
    string? TimestampUtc,
    string? Notes,
    IReadOnlyList<BenchmarkMetricInfo> Metrics,
    int TestCount);

public sealed record BenchmarkMetricInfo(string Test, string Metric, double? Value);

public sealed record BenchmarkEvaluationInfo(
    string Id,
    string Title,
    string? Description,
    int SubjectCount,
    int SampleCount,
    int PairCount,
    int RatingCount,
    int RaterCount,
    string? LastRatingUtc,
    BenchmarkEvaluationSummary? Summary);

public sealed record BenchmarkEvaluationSummary(
    string EvaluationId,
    int PairCount,
    int RatingCount,
    IReadOnlyList<BenchmarkCriterionSummary> Criteria);

public sealed record BenchmarkCriterionSummary(
    string Id,
    string Label,
    IReadOnlyList<BenchmarkContenderScore> Contenders);

public sealed record BenchmarkContenderScore(
    string Preset,
    int Wins,
    int Losses,
    int Ties,
    int BothBad,
    double? WinRate,
    double? WinRateCiLow,
    double? WinRateCiHigh,
    double? BradleyTerry);

// --- Quality evaluation protocol / pair / artifact / promotion support types ---

public sealed record BenchmarkCriterionInfo(string Id, string Label, bool Required);

public sealed record BenchmarkProtocolInfo(
    string Design,
    bool RandomizeOrder,
    bool AllowTie,
    bool AllowBothBad,
    IReadOnlyList<BenchmarkCriterionInfo> Criteria);

/// <summary>Evaluation definition used by the API for the blind A/B Evaluate page.</summary>
public sealed record BenchmarkEvaluationDefinition(
    string Id,
    string Title,
    string? Description,
    BenchmarkProtocolInfo Protocol);

/// <summary>
/// One blind pair for a specific rater. Deliberately carries no preset, model or engine names:
/// only opaque sample ids and their artifact URLs.
/// </summary>
public sealed record BenchmarkPairInfo(
    string Id,
    string Subject,
    string SubjectLabel,
    BenchmarkPairSampleInfo A,
    BenchmarkPairSampleInfo B);

public sealed record BenchmarkPairSampleInfo(
    string SampleId,
    string Url,
    string Mime,
    double? DurationMs);

public sealed record BenchmarkRatingResult(bool Ok, string? RatingId, string Message);

public sealed record BenchmarkArtifactRef(string SampleId, string FilePath, string Mime, string? FileName);

public sealed record BenchmarkPromoteResult(
    bool Ok,
    string? SampleId,
    bool AlreadyPromoted,
    string Message,
    string? ArtifactSha256);

/// <summary>
/// Rating body POSTed to <c>/api/benchmarks/evaluations/{evaluationId}/ratings</c>. The server
/// fills id/schema/timestamp/evaluation when appending the JSONL line.
/// </summary>
public sealed class BenchmarkRatingRequest
{
    public string PairId { get; set; } = "";
    public string? Subject { get; set; }
    public string Rater { get; set; } = "";
    public string DisplayedA { get; set; } = "";
    public string DisplayedB { get; set; } = "";
    public Dictionary<string, string> Criteria { get; set; } = new();
    public string? Notes { get; set; }
    public Dictionary<string, double>? ListenMs { get; set; }
}

/// <summary>
/// Promotion request POSTed to <c>/api/benchmarks/promote</c>. The endpoint fills the
/// PlaygroundRun-derived properties (PresetName, MediaId, TotalMs) before calling the service.
/// </summary>
public sealed class BenchmarkPromoteRequest
{
    public string RunId { get; set; } = "";
    public string CaseId { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string? Notes { get; set; }

    // Filled server-side from the PlaygroundRuns row; not required in the public POST body.
    public string? PresetName { get; set; }
    public string? MediaId { get; set; }
    public double? TotalMs { get; set; }
}
