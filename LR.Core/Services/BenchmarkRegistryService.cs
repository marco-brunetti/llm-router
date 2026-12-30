using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using LR.Core.Interfaces;
using LR.Core.Models.Benchmarks;

namespace LR.Core.Services;

/// <summary>
/// File-based reader/writer for the benchmark registry under <c>benchmarks/</c>. Reads are
/// defensive: malformed or unreadable files are skipped instead of failing the Overview or pages.
/// Registry files use snake_case keys; API serialization happens in the endpoint layer.
/// </summary>
public sealed class BenchmarkRegistryService : IBenchmarkRegistryService
{
    private static readonly JsonSerializerOptions IndentedJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] AllowedCriterionValues = ["a", "b", "tie", "both_bad"];
    private const double WilsonZ = 1.96;
    private const int MaxPairIterations = 1000;

    private static readonly HashSet<string> AllowedArtifactExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".mp3", ".flac", ".ogg", ".opus", ".m4a",
        ".png", ".jpg", ".jpeg", ".webp", ".gif",
        ".mp4", ".webm", ".avi",
        ".mid", ".midi",
        ".abc", ".json", ".txt", ".bin",
    };

    private static readonly Dictionary<string, string> MimeByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".wav"] = "audio/wav",
        [".mp3"] = "audio/mpeg",
        [".flac"] = "audio/flac",
        [".ogg"] = "audio/ogg",
        [".opus"] = "audio/ogg",
        [".m4a"] = "audio/mp4",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".gif"] = "image/gif",
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".avi"] = "video/x-msvideo",
        [".mid"] = "audio/midi",
        [".midi"] = "audio/midi",
        [".abc"] = "text/vnd.abc",
        [".json"] = "application/json",
        [".txt"] = "text/plain",
        [".bin"] = "application/octet-stream",
    };

    private static readonly Dictionary<string, string> ExtensionByMime = new(StringComparer.OrdinalIgnoreCase)
    {
        ["audio/wav"] = ".wav",
        ["audio/x-wav"] = ".wav",
        ["audio/wave"] = ".wav",
        ["audio/mpeg"] = ".mp3",
        ["audio/mp3"] = ".mp3",
        ["audio/flac"] = ".flac",
        ["audio/x-flac"] = ".flac",
        ["audio/ogg"] = ".ogg",
        ["audio/opus"] = ".ogg",
        ["audio/mp4"] = ".m4a",
        ["audio/m4a"] = ".m4a",
        ["audio/x-m4a"] = ".m4a",
        ["image/png"] = ".png",
        ["image/jpeg"] = ".jpg",
        ["image/jpg"] = ".jpg",
        ["image/webp"] = ".webp",
        ["image/gif"] = ".gif",
        ["video/mp4"] = ".mp4",
        ["video/webm"] = ".webm",
        ["video/x-msvideo"] = ".avi",
        ["video/avi"] = ".avi",
        ["audio/midi"] = ".mid",
        ["audio/x-midi"] = ".mid",
        ["text/vnd.abc"] = ".abc",
        ["application/json"] = ".json",
        ["text/plain"] = ".txt",
        ["application/octet-stream"] = ".bin",
    };

    private readonly object _writeLock = new();
    private readonly string _rootPath;
    private readonly string _artifactRoot;
    private readonly bool _available;
    private readonly string? _warning;

    public BenchmarkRegistryService(string? configuredRoot = null, string? configuredArtifactRoot = null, string? baseDirectory = null)
    {
        var root = ResolveRoot(configuredRoot, baseDirectory);
        _rootPath = root ?? "";
        _available = root is not null && Directory.Exists(root) && Directory.Exists(Path.Combine(root, "cases"));
        _warning = _available
            ? null
            : root is null
                ? "Benchmark registry not found. Set BenchmarkRegistry:RootPath or LR_BENCHMARK_ROOT, or run from a checkout containing benchmarks/cases."
                : $"Benchmark registry not found at '{root}' (expected a cases/ directory).";
        _artifactRoot = ResolveArtifactRoot(configuredArtifactRoot, root);
    }

    public string RootPath => _rootPath;
    public string ArtifactRoot => _artifactRoot;
    public bool IsAvailable => _available;
    public string? Warning => _warning;

    // ------------------------------------------------------------------
    // Discovery
    // ------------------------------------------------------------------

    private static string? ResolveRoot(string? configuredRoot, string? baseDirectory)
    {
        if (!string.IsNullOrWhiteSpace(configuredRoot))
            return NormalizeRootCandidate(configuredRoot.Trim());

        var envRoot = Environment.GetEnvironmentVariable("LR_BENCHMARK_ROOT");
        if (!string.IsNullOrWhiteSpace(envRoot))
            return NormalizeRootCandidate(envRoot.Trim());

        try
        {
            var start = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
            var dir = new DirectoryInfo(Path.GetFullPath(start));
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "benchmarks");
                if (Directory.Exists(Path.Combine(candidate, "cases")))
                    return candidate;
                dir = dir.Parent;
            }
        }
        catch
        {
            // Discovery is best-effort; unavailable registry renders an empty state.
        }
        return null;
    }

    private static string NormalizeRootCandidate(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch { return path; }
        // Accept either the benchmarks/ directory itself or a repository root containing benchmarks/.
        if (!Directory.Exists(Path.Combine(full, "cases")) &&
            Directory.Exists(Path.Combine(full, "benchmarks", "cases")))
        {
            return Path.Combine(full, "benchmarks");
        }
        return full;
    }

    private static string ResolveArtifactRoot(string? configuredArtifactRoot, string? root)
    {
        if (!string.IsNullOrWhiteSpace(configuredArtifactRoot))
            return SafeFullPath(configuredArtifactRoot.Trim());
        var envArtifact = Environment.GetEnvironmentVariable("LR_BENCHMARK_ARTIFACT_ROOT");
        if (!string.IsNullOrWhiteSpace(envArtifact))
            return SafeFullPath(envArtifact.Trim());
        return root is null ? "" : Path.Combine(root, "artifacts");

        static string SafeFullPath(string path)
        {
            try { return Path.GetFullPath(path); }
            catch { return path; }
        }
    }

    // ------------------------------------------------------------------
    // Overview / profiles / cases / runs
    // ------------------------------------------------------------------

    public BenchmarkOverview GetOverview()
    {
        if (!IsAvailable)
            return new BenchmarkOverview(false, _warning, _rootPath, [], [], [], []);
        return new BenchmarkOverview(true, _warning, _rootPath, GetProfiles(), GetCases(), LoadRunsInternal(), LoadEvaluations());
    }

    public IReadOnlyList<BenchmarkCaseInfo> GetCases() =>
        LoadCasesInternal().Select(c => c.Info).ToList();

    public IReadOnlyList<BenchmarkProfileInfo> GetProfiles() => LoadProfilesInternal();

    public BenchmarkProfileInfo? GetProfileForPreset(string? presetName)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(presetName)) return null;
        var name = presetName.Trim();
        return GetProfiles().FirstOrDefault(p =>
            p.Presets.Any(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase)));
    }

    private List<BenchmarkProfileInfo> LoadProfilesInternal()
    {
        var profiles = new List<BenchmarkProfileInfo>();
        if (!IsAvailable) return profiles;
        var dir = Path.Combine(_rootPath, "profiles");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in SafeEnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly))
        {
            if (TryLoadObject(path) is not { } root) continue;
            var id = NullIfEmpty(Str(root, "id"));
            if (string.IsNullOrEmpty(id) || !seen.Add(id)) continue;
            var title = NullIfEmpty(Str(root, "title")) ?? id;
            profiles.Add(new BenchmarkProfileInfo(
                id,
                title,
                NullIfEmpty(Str(root, "license")),
                NullIfEmpty(Str(root, "commercial_use")),
                NullIfEmpty(Str(root, "status")),
                NullIfEmpty(Str(root, "summary")),
                ReadStringList(root, "models"),
                ReadStringList(root, "presets"),
                ReadStringList(root, "engines"),
                ReadStringList(root, "recommended_for"),
                ReadStringList(root, "avoid_for"),
                ReadStringList(root, "known_issues"),
                NullIfEmpty(Str(root, "notes")),
                NullIfEmpty(Str(root, "updated")),
                ReadStringList(root, "evaluation_ids")));
        }
        profiles.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return profiles;
    }

    private List<LoadedCase> LoadCasesInternal()
    {
        var result = new List<LoadedCase>();
        if (!IsAvailable) return result;
        var dir = Path.Combine(_rootPath, "cases");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in SafeEnumerateFiles(dir, "*.json", SearchOption.AllDirectories))
        {
            if (TryLoadObject(path) is not { } root) continue;
            var id = NullIfEmpty(Str(root, "id"));
            if (string.IsNullOrEmpty(id) || !seen.Add(id)) continue;
            var title = NullIfEmpty(Str(root, "title")) ?? id;
            var kind = NullIfEmpty(Str(root, "kind")) ?? "performance";

            var subjects = new List<BenchmarkSubjectInfo>();
            var seenSubjects = new HashSet<string>(StringComparer.Ordinal);
            if (root["subjects"] is JsonArray subjectArray)
            {
                foreach (var item in subjectArray)
                {
                    if (item is not JsonObject so) continue;
                    var sid = NullIfEmpty(Str(so, "id"));
                    if (string.IsNullOrEmpty(sid) || !seenSubjects.Add(sid)) continue;
                    var label = NullIfEmpty(Str(so, "label")) ?? sid;
                    subjects.Add(new BenchmarkSubjectInfo(sid, label));
                }
            }

            var info = new BenchmarkCaseInfo(
                id,
                title,
                kind,
                NullIfEmpty(Str(root, "modality")),
                NullIfEmpty(Str(root, "task")),
                NullIfEmpty(Str(root, "description")),
                subjects);
            result.Add(new LoadedCase(info, ParseProtocol(root)));
        }
        result.Sort((a, b) => string.CompareOrdinal(a.Info.Id, b.Info.Id));
        return result;
    }

    private static BenchmarkProtocolInfo ParseProtocol(JsonObject root)
    {
        var protocol = root["protocol"] as JsonObject;
        var design = NullIfEmpty(protocol is null ? null : Str(protocol, "design")) ?? "pairwise-blind";
        var randomizeOrder = GetBool(protocol, "randomize_order", true);
        var allowTie = GetBool(protocol, "allow_tie", true);
        var allowBothBad = GetBool(protocol, "allow_both_bad", true);

        var criteria = new List<BenchmarkCriterionInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (protocol?["criteria"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject co) continue;
                var cid = NullIfEmpty(Str(co, "id"));
                if (string.IsNullOrEmpty(cid) || !seen.Add(cid)) continue;
                var label = NullIfEmpty(Str(co, "label")) ?? cid;
                var required = GetBool(co, "required", false);
                criteria.Add(new BenchmarkCriterionInfo(cid, label, required));
            }
        }
        if (criteria.Count == 0)
            criteria.Add(new BenchmarkCriterionInfo("overall", "Overall preference", true));

        return new BenchmarkProtocolInfo(design, randomizeOrder, allowTie, allowBothBad, criteria);
    }

    private List<BenchmarkRunInfo> LoadRunsInternal()
    {
        var runs = new List<BenchmarkRunInfo>();
        if (!IsAvailable) return runs;
        var dir = Path.Combine(_rootPath, "results");
        foreach (var path in SafeEnumerateFiles(dir, "*.json", SearchOption.AllDirectories))
        {
            if (TryLoadObject(path) is not { } root) continue;
            var runId = NullIfEmpty(Str(root, "run_id"));
            if (string.IsNullOrEmpty(runId)) continue;

            var caseObj = root["case"] as JsonObject;
            var modelObj = root["model"] as JsonObject;
            var engineObj = root["engine"] as JsonObject;

            var metrics = new List<BenchmarkMetricInfo>();
            var testCount = 0;
            if (root["tests"] is JsonObject tests)
            {
                foreach (var (testName, testNode) in tests)
                {
                    if (testNode is not JsonObject testObj) continue;
                    testCount++;
                    foreach (var (metricName, metricNode) in testObj)
                    {
                        if (GetDoubleValue(metricNode) is { } number)
                            metrics.Add(new BenchmarkMetricInfo(testName, metricName, number));
                    }
                }
            }

            runs.Add(new BenchmarkRunInfo(
                runId,
                NullIfEmpty(Str(root, "status")) ?? "",
                caseObj is null ? "" : NullIfEmpty(Str(caseObj, "id")) ?? "",
                modelObj is null ? "" : NullIfEmpty(Str(modelObj, "id")) ?? "",
                engineObj is null ? "" : NullIfEmpty(Str(engineObj, "name")) ?? "",
                engineObj is null ? "" : NullIfEmpty(Str(engineObj, "version")) ?? "",
                NullIfEmpty(Str(root, "timestamp_utc")),
                NullIfEmpty(Str(root, "notes")),
                metrics,
                testCount));
        }
        runs.Sort((a, b) =>
        {
            var cmp = string.CompareOrdinal(b.TimestampUtc ?? "", a.TimestampUtc ?? "");
            return cmp != 0 ? cmp : string.CompareOrdinal(a.RunId, b.RunId);
        });
        return runs;
    }

    // ------------------------------------------------------------------
    // Quality cases, samples, pairs
    // ------------------------------------------------------------------

    private LoadedCase? FindQualityCase(string evaluationId) =>
        LoadCasesInternal().FirstOrDefault(c =>
            IsQuality(c.Info) && string.Equals(c.Info.Id, evaluationId, StringComparison.Ordinal));

    private static bool IsQuality(BenchmarkCaseInfo info) =>
        string.Equals(info.Kind, "quality", StringComparison.OrdinalIgnoreCase);

    public BenchmarkEvaluationDefinition? GetEvaluationDefinition(string evaluationId)
    {
        if (!IsAvailable || !IsSafeSegment(evaluationId)) return null;
        var c = FindQualityCase(evaluationId);
        return c is null
            ? null
            : new BenchmarkEvaluationDefinition(c.Info.Id, c.Info.Title, c.Info.Description, c.Protocol);
    }

    private List<LoadedSample> LoadSamples(string evaluationId)
    {
        var result = new List<LoadedSample>();
        if (!IsAvailable || !IsSafeSegment(evaluationId)) return result;
        var dir = Path.Combine(_rootPath, "evaluations", evaluationId, "samples");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in SafeEnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly))
        {
            if (TryLoadObject(path) is not { } root) continue;
            var id = NullIfEmpty(Str(root, "id")) ?? Path.GetFileNameWithoutExtension(path);
            var evaluation = NullIfEmpty(Str(root, "evaluation"));
            if (evaluation is not null && !string.Equals(evaluation, evaluationId, StringComparison.Ordinal)) continue;
            var subject = NullIfEmpty(Str(root, "subject")) ?? "";
            var preset = NullIfEmpty(Str(root, "preset")) ?? "";
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(subject) || string.IsNullOrEmpty(preset)) continue;
            if (!seen.Add(id)) continue;

            var artifact = root["artifact"] as JsonObject;
            var artifactFile = artifact is null ? null : NullIfEmpty(Str(artifact, "file"));
            var mime = artifact is null ? null : NullIfEmpty(Str(artifact, "mime"));
            var duration = artifact is null ? null : GetDouble(artifact, "duration_ms");
            var source = root["source"] as JsonObject;

            result.Add(new LoadedSample(
                id,
                evaluationId,
                NullIfEmpty(Str(root, "case")) ?? evaluationId,
                subject,
                preset,
                NullIfEmpty(Str(root, "model_id")),
                NullIfEmpty(Str(root, "server")),
                NullIfEmpty(Str(root, "engine")),
                NullIfEmpty(Str(root, "created_utc")),
                artifactFile,
                string.IsNullOrWhiteSpace(mime)
                    ? MimeForExtension(Path.GetExtension(artifactFile ?? ""))
                    : mime,
                duration,
                source is null ? null : NullIfEmpty(Str(source, "kind")),
                source is null ? null : NullIfEmpty(Str(source, "run_id")),
                source is null ? null : NullIfEmpty(Str(source, "media_id")),
                source is null ? null : NullIfEmpty(Str(source, "label")),
                artifact is null ? null : NullIfEmpty(Str(artifact, "sha256")),
                NullIfEmpty(Str(root, "notes")),
                ExtractSeed(root),
                path));
        }
        result.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return result;
    }

    public IReadOnlyList<BenchmarkPairInfo> GetPairs(string evaluationId, string rater)
    {
        if (!IsAvailable || !IsSafeSegment(evaluationId)) return [];
        var caseEntry = FindQualityCase(evaluationId);
        if (caseEntry is null) return [];
        var samples = LoadSamples(evaluationId);
        var pairs = BuildPairs(evaluationId, caseEntry, samples);
        var normalizedRater = NormalizeRaterName(rater);
        var result = new List<BenchmarkPairInfo>(pairs.Count);
        foreach (var pair in pairs)
        {
            var first = pair.First;
            var second = pair.Second;
            if (caseEntry.Protocol.RandomizeOrder && ShouldSwapForRater(normalizedRater, pair.Id))
                (first, second) = (second, first);
            result.Add(new BenchmarkPairInfo(
                pair.Id,
                pair.Subject,
                pair.SubjectLabel,
                ToPairSample(evaluationId, first),
                ToPairSample(evaluationId, second)));
        }
        return result;
    }

    private static BenchmarkPairSampleInfo ToPairSample(string evaluationId, LoadedSample sample)
    {
        var mime = string.IsNullOrWhiteSpace(sample.Mime)
            ? MimeForExtension(Path.GetExtension(sample.ArtifactFile ?? ""))
            : sample.Mime;
        var url = $"/api/benchmarks/evaluations/{Uri.EscapeDataString(evaluationId)}/artifacts/{Uri.EscapeDataString(sample.Id)}";
        return new BenchmarkPairSampleInfo(sample.Id, url, mime, sample.DurationMs);
    }

    private static List<PairDef> BuildPairs(string evaluationId, LoadedCase caseEntry, IReadOnlyList<LoadedSample> samples)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        var subjectOrder = new List<string>();
        var seenSubjects = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in caseEntry.Info.Subjects)
        {
            if (!labels.ContainsKey(s.Id)) labels[s.Id] = s.Label;
            if (seenSubjects.Add(s.Id)) subjectOrder.Add(s.Id);
        }
        foreach (var subject in samples.Select(x => x.Subject).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
            if (seenSubjects.Add(subject)) subjectOrder.Add(subject);

        var result = new List<PairDef>();
        var pairIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var subject in subjectOrder)
        {
            var subjectSamples = samples.Where(s => string.Equals(s.Subject, subject, StringComparison.Ordinal)).ToList();
            if (subjectSamples.Count == 0) continue;
            var subjectLabel = labels.TryGetValue(subject, out var label) && !string.IsNullOrWhiteSpace(label) ? label : subject;

            var byPreset = subjectSamples
                .GroupBy(s => s.Preset, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.OrderBy(s => s.Id, StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
            var presets = byPreset.Keys.OrderBy(p => p, StringComparer.Ordinal).ToList();

            for (var i = 0; i < presets.Count; i++)
            {
                for (var j = i + 1; j < presets.Count; j++)
                {
                    var left = byPreset[presets[i]];
                    var right = byPreset[presets[j]];
                    var leftSeeded = FirstBySeed(left);
                    var rightSeeded = FirstBySeed(right);
                    var commonSeeds = leftSeeded.Keys
                        .Intersect(rightSeeded.Keys, StringComparer.Ordinal)
                        .OrderBy(s => s, StringComparer.Ordinal)
                        .ToList();

                    if (commonSeeds.Count > 0)
                    {
                        foreach (var seed in commonSeeds)
                            AddPair(evaluationId, subject, subjectLabel, leftSeeded[seed], rightSeeded[seed], seedMismatch: false, result, pairIds);
                    }
                    else
                    {
                        var a = left[0];
                        var b = right[0];
                        var seedMismatch = !string.Equals(a.Seed, b.Seed, StringComparison.Ordinal);
                        AddPair(evaluationId, subject, subjectLabel, a, b, seedMismatch, result, pairIds);
                    }
                }
            }
        }
        return result;
    }

    private static Dictionary<string, LoadedSample> FirstBySeed(IEnumerable<LoadedSample> samples)
    {
        var map = new Dictionary<string, LoadedSample>(StringComparer.Ordinal);
        foreach (var sample in samples)
        {
            if (string.IsNullOrEmpty(sample.Seed)) continue;
            map.TryAdd(sample.Seed, sample);
        }
        return map;
    }

    private static void AddPair(
        string evaluationId,
        string subject,
        string subjectLabel,
        LoadedSample a,
        LoadedSample b,
        bool seedMismatch,
        List<PairDef> result,
        HashSet<string> pairIds)
    {
        if (string.Equals(a.Id, b.Id, StringComparison.Ordinal)) return;
        if (string.Equals(a.Preset, b.Preset, StringComparison.Ordinal)) return;
        LoadedSample first, second;
        if (string.CompareOrdinal(a.Id, b.Id) <= 0)
        {
            first = a;
            second = b;
        }
        else
        {
            first = b;
            second = a;
        }
        var id = PairId(evaluationId, subject, first.Id, second.Id);
        if (!pairIds.Add(id)) return;
        result.Add(new PairDef(id, subject, subjectLabel, first, second, seedMismatch));
    }

    private static string PairId(string evaluationId, string subject, string firstSampleId, string secondSampleId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{evaluationId}|{subject}|{firstSampleId}|{secondSampleId}"));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    private static bool ShouldSwapForRater(string normalizedRater, string pairId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{normalizedRater}|{pairId}"));
        return (hash[0] & 1) == 1;
    }

    // ------------------------------------------------------------------
    // Ratings
    // ------------------------------------------------------------------

    public BenchmarkRatingResult AddRating(string evaluationId, BenchmarkRatingRequest request)
    {
        if (!IsAvailable) return new(false, null, _warning ?? "Benchmark registry is unavailable.");
        if (!IsSafeSegment(evaluationId)) return new(false, null, "Invalid evaluation id.");
        if (request is null) return new(false, null, "Rating body is required.");
        var caseEntry = FindQualityCase(evaluationId);
        if (caseEntry is null) return new(false, null, $"Unknown quality evaluation '{evaluationId}'.");

        var rater = NormalizeRaterName(request.Rater);
        if (string.IsNullOrEmpty(rater)) return new(false, null, "Rater name is required.");

        var samples = LoadSamples(evaluationId);
        var pairs = BuildPairs(evaluationId, caseEntry, samples);
        var pairId = request.PairId?.Trim() ?? "";
        var pair = pairs.FirstOrDefault(p => string.Equals(p.Id, pairId, StringComparison.Ordinal));
        if (pair is null) return new(false, null, "Unknown pair for this evaluation.");

        var displayedA = request.DisplayedA?.Trim() ?? "";
        var displayedB = request.DisplayedB?.Trim() ?? "";
        var validOrder =
            (string.Equals(displayedA, pair.First.Id, StringComparison.Ordinal) && string.Equals(displayedB, pair.Second.Id, StringComparison.Ordinal)) ||
            (string.Equals(displayedA, pair.Second.Id, StringComparison.Ordinal) && string.Equals(displayedB, pair.First.Id, StringComparison.Ordinal));
        if (!validOrder)
            return new(false, null, "displayedA/displayedB do not identify the two samples of this pair.");
        if (!string.IsNullOrWhiteSpace(request.Subject) &&
            !string.Equals(request.Subject.Trim(), pair.Subject, StringComparison.Ordinal))
            return new(false, null, "subject does not match the pair subject.");

        var criteriaById = new Dictionary<string, BenchmarkCriterionInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var criterion in caseEntry.Protocol.Criteria)
            criteriaById.TryAdd(criterion.Id, criterion);

        var normalizedCriteria = new Dictionary<string, string>(StringComparer.Ordinal);
        if (request.Criteria is not null)
        {
            foreach (var (rawKey, rawValue) in request.Criteria)
            {
                var key = rawKey?.Trim() ?? "";
                if (key.Length == 0 || !criteriaById.TryGetValue(key, out var criterion))
                    return new(false, null, $"Unknown criterion '{rawKey}'.");
                if (normalizedCriteria.ContainsKey(criterion.Id))
                    return new(false, null, $"Duplicate criterion '{criterion.Id}'.");
                var value = rawValue?.Trim().ToLowerInvariant() ?? "";
                if (!AllowedCriterionValues.Contains(value, StringComparer.Ordinal))
                    return new(false, null, $"Invalid value '{rawValue}' for criterion '{criterion.Id}'.");
                if (value == "tie" && !caseEntry.Protocol.AllowTie)
                    return new(false, null, "Ties are not allowed for this evaluation.");
                if (value == "both_bad" && !caseEntry.Protocol.AllowBothBad)
                    return new(false, null, "both_bad is not allowed for this evaluation.");
                normalizedCriteria[criterion.Id] = value;
            }
        }
        if (!normalizedCriteria.Keys.Any(k => string.Equals(k, "overall", StringComparison.OrdinalIgnoreCase)))
            return new(false, null, "Criterion 'overall' is required.");
        foreach (var required in caseEntry.Protocol.Criteria.Where(c => c.Required))
        {
            if (!normalizedCriteria.ContainsKey(required.Id))
                return new(false, null, $"Criterion '{required.Id}' is required.");
        }

        var listenMs = new Dictionary<string, double>(StringComparer.Ordinal);
        if (request.ListenMs is not null)
        {
            foreach (var (rawKey, value) in request.ListenMs)
            {
                var key = rawKey?.Trim() ?? "";
                if (key.Length == 0 || key.Length > 32) continue;
                if (double.IsNaN(value) || double.IsInfinity(value) || value < 0)
                    return new(false, null, "listen_ms values must be non-negative numbers.");
                listenMs[key] = value;
            }
        }

        var ratingId = Guid.NewGuid().ToString("N");
        var timestamp = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var line = new JsonObject
        {
            ["schema"] = 1,
            ["id"] = ratingId,
            ["evaluation"] = evaluationId,
            ["pair_id"] = pair.Id,
            ["subject"] = pair.Subject,
            ["rater"] = rater,
            ["timestamp_utc"] = timestamp,
            ["displayed_a"] = displayedA,
            ["displayed_b"] = displayedB,
            ["criteria"] = StringMapToJson(normalizedCriteria),
            ["notes"] = request.Notes?.Trim() ?? "",
            ["listen_ms"] = DoubleMapToJson(listenMs),
        };

        try
        {
            var dir = Path.Combine(_rootPath, "evaluations", evaluationId, "ratings");
            var path = Path.Combine(dir, rater + ".jsonl");
            var json = line.ToJsonString();
            lock (_writeLock)
            {
                Directory.CreateDirectory(dir);
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                writer.Write(json);
                writer.Write('\n');
                writer.Flush();
                stream.Flush(true);
            }
        }
        catch (Exception ex)
        {
            return new(false, null, $"Could not save rating: {ex.Message}");
        }

        return new(true, ratingId, "Rating saved.");
    }

    public IReadOnlyList<string> GetRatedPairIds(string evaluationId, string rater)
    {
        if (!IsAvailable || !IsSafeSegment(evaluationId)) return [];
        var normalizedRater = NormalizeRaterName(rater);
        if (string.IsNullOrEmpty(normalizedRater)) return [];
        return LoadRatings(evaluationId)
            .Where(r => string.Equals(r.Rater, normalizedRater, StringComparison.Ordinal))
            .Select(r => r.PairId)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();
    }

    private List<LoadedRating> LoadRatings(string evaluationId)
    {
        var ratings = new List<LoadedRating>();
        if (!IsAvailable || !IsSafeSegment(evaluationId)) return ratings;
        var dir = Path.Combine(_rootPath, "evaluations", evaluationId, "ratings");
        foreach (var path in SafeEnumerateFiles(dir, "*.jsonl", SearchOption.TopDirectoryOnly))
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                string? line;
                while ((line = reader.ReadLine()) is not null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    JsonNode? node;
                    try { node = JsonNode.Parse(line); }
                    catch { continue; }
                    if (node is not JsonObject obj) continue;

                    var evaluation = Str(obj, "evaluation");
                    if (!string.IsNullOrEmpty(evaluation) && !string.Equals(evaluation, evaluationId, StringComparison.Ordinal))
                        continue;
                    var pairId = NullIfEmpty(Str(obj, "pair_id"));
                    if (string.IsNullOrEmpty(pairId)) continue;
                    var rater = NormalizeRaterName(Str(obj, "rater"));
                    if (string.IsNullOrEmpty(rater)) continue;
                    var displayedA = NullIfEmpty(Str(obj, "displayed_a"));
                    var displayedB = NullIfEmpty(Str(obj, "displayed_b"));
                    if (string.IsNullOrEmpty(displayedA) || string.IsNullOrEmpty(displayedB)) continue;

                    var criteria = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (obj["criteria"] is JsonObject criteriaObj)
                    {
                        foreach (var (key, valueNode) in criteriaObj)
                        {
                            if (valueNode is JsonValue v && TryGetString(v, out var s) && !string.IsNullOrWhiteSpace(s))
                                criteria[key] = s.Trim().ToLowerInvariant();
                        }
                    }

                    ratings.Add(new LoadedRating(
                        NullIfEmpty(Str(obj, "id")) ?? "",
                        evaluationId,
                        pairId,
                        NullIfEmpty(Str(obj, "subject")) ?? "",
                        rater,
                        NullIfEmpty(Str(obj, "timestamp_utc")) ?? "",
                        displayedA,
                        displayedB,
                        criteria,
                        Str(obj, "notes") ?? ""));
                }
            }
            catch
            {
                // Skip unreadable ratings files; the rest of the registry remains usable.
            }
        }
        return ratings;
    }

    // ------------------------------------------------------------------
    // Evaluation info / summary statistics
    // ------------------------------------------------------------------

    public BenchmarkEvaluationInfo? GetEvaluationInfo(string evaluationId)
    {
        if (!IsAvailable || !IsSafeSegment(evaluationId)) return null;
        var caseEntry = FindQualityCase(evaluationId);
        if (caseEntry is null) return null;
        var samples = LoadSamples(evaluationId);
        var pairs = BuildPairs(evaluationId, caseEntry, samples);
        var ratings = LoadRatings(evaluationId);
        return BuildEvaluationInfo(evaluationId, caseEntry, samples, pairs, ratings);
    }

    public BenchmarkEvaluationSummary? GetEvaluationSummary(string evaluationId)
    {
        if (!IsAvailable || !IsSafeSegment(evaluationId)) return null;
        var caseEntry = FindQualityCase(evaluationId);
        if (caseEntry is null) return null;
        var samples = LoadSamples(evaluationId);
        var pairs = BuildPairs(evaluationId, caseEntry, samples);
        var ratings = LoadRatings(evaluationId);
        return BuildSummary(evaluationId, caseEntry, samples, pairs, ratings);
    }

    private IReadOnlyList<BenchmarkEvaluationInfo> LoadEvaluations()
    {
        var result = new List<BenchmarkEvaluationInfo>();
        foreach (var caseEntry in LoadCasesInternal().Where(c => IsQuality(c.Info)).OrderBy(c => c.Info.Id, StringComparer.Ordinal))
        {
            var id = caseEntry.Info.Id;
            var samples = LoadSamples(id);
            var pairs = BuildPairs(id, caseEntry, samples);
            var ratings = LoadRatings(id);
            result.Add(BuildEvaluationInfo(id, caseEntry, samples, pairs, ratings));
        }
        return result;
    }

    private static BenchmarkEvaluationInfo BuildEvaluationInfo(
        string evaluationId,
        LoadedCase caseEntry,
        IReadOnlyList<LoadedSample> samples,
        IReadOnlyList<PairDef> pairs,
        IReadOnlyList<LoadedRating> ratings)
    {
        var summary = BuildSummary(evaluationId, caseEntry, samples, pairs, ratings);
        var subjectCount = caseEntry.Info.Subjects.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count();
        if (subjectCount == 0)
            subjectCount = samples.Select(s => s.Subject).Distinct(StringComparer.Ordinal).Count();
        var raterCount = ratings.Select(r => r.Rater).Distinct(StringComparer.OrdinalIgnoreCase).Count();

        string? lastRatingUtc = null;
        var lastRatingTs = DateTimeOffset.MinValue;
        foreach (var rating in ratings)
        {
            if (string.IsNullOrEmpty(rating.TimestampUtc)) continue;
            if (DateTimeOffset.TryParse(rating.TimestampUtc, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var ts))
            {
                if (lastRatingUtc is null || ts > lastRatingTs)
                {
                    lastRatingUtc = rating.TimestampUtc;
                    lastRatingTs = ts;
                }
            }
            else if (lastRatingUtc is null)
            {
                lastRatingUtc = rating.TimestampUtc;
            }
        }

        return new BenchmarkEvaluationInfo(
            caseEntry.Info.Id,
            caseEntry.Info.Title,
            caseEntry.Info.Description,
            subjectCount,
            samples.Count,
            pairs.Count,
            ratings.Count,
            raterCount,
            lastRatingUtc,
            summary);
    }

    private static BenchmarkEvaluationSummary BuildSummary(
        string evaluationId,
        LoadedCase caseEntry,
        IReadOnlyList<LoadedSample> samples,
        IReadOnlyList<PairDef> pairs,
        IReadOnlyList<LoadedRating> ratings)
    {
        var presets = samples
            .Select(s => s.Preset)
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        var samplePreset = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var sample in samples)
            samplePreset[sample.Id] = sample.Preset;

        var criteriaList = new List<BenchmarkCriterionInfo>();
        var seenCriteria = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var criterion in caseEntry.Protocol.Criteria)
            if (seenCriteria.Add(criterion.Id)) criteriaList.Add(criterion);
        var accumulators = criteriaList.ToDictionary(
            c => c.Id,
            _ => new CriterionAccumulator(presets),
            StringComparer.Ordinal);

        foreach (var rating in ratings)
        {
            if (!samplePreset.TryGetValue(rating.DisplayedA, out var presetA)) continue;
            if (!samplePreset.TryGetValue(rating.DisplayedB, out var presetB)) continue;
            if (string.Equals(presetA, presetB, StringComparison.Ordinal)) continue;

            foreach (var criterion in criteriaList)
            {
                if (!rating.Criteria.TryGetValue(criterion.Id, out var value)) continue;
                var acc = accumulators[criterion.Id];
                switch (value)
                {
                    case "a": acc.RecordWin(presetA, presetB); break;
                    case "b": acc.RecordWin(presetB, presetA); break;
                    case "tie": acc.RecordTie(presetA, presetB); break;
                    case "both_bad": acc.RecordBothBad(presetA, presetB); break;
                }
            }
        }

        var criterionSummaries = new List<BenchmarkCriterionSummary>(criteriaList.Count);
        foreach (var criterion in criteriaList)
        {
            var acc = accumulators[criterion.Id];
            var bt = ComputeBradleyTerry(presets, acc);
            var contenderScores = new List<BenchmarkContenderScore>(presets.Count);
            foreach (var preset in presets)
            {
                var stats = acc.StatsFor(preset);
                var decisive = stats.Wins + stats.Losses;
                double? winRate = decisive > 0 ? stats.Wins / (double)decisive : null;
                double? ciLow = null;
                double? ciHigh = null;
                if (decisive > 0)
                {
                    var (low, high) = WilsonInterval(stats.Wins, decisive);
                    ciLow = low;
                    ciHigh = high;
                }
                double? btScore = bt is not null && bt.TryGetValue(preset, out var strength) ? strength : null;
                contenderScores.Add(new BenchmarkContenderScore(
                    preset,
                    stats.Wins,
                    stats.Losses,
                    stats.Ties,
                    stats.BothBad,
                    winRate,
                    ciLow,
                    ciHigh,
                    btScore));
            }
            criterionSummaries.Add(new BenchmarkCriterionSummary(criterion.Id, criterion.Label, contenderScores));
        }

        return new BenchmarkEvaluationSummary(evaluationId, pairs.Count, ratings.Count, criterionSummaries);
    }

    private static (double Low, double High) WilsonInterval(int wins, int total)
    {
        var n = (double)total;
        var p = wins / n;
        var z2 = WilsonZ * WilsonZ;
        var denom = 1.0 + z2 / n;
        var center = (p + z2 / (2.0 * n)) / denom;
        var half = WilsonZ * Math.Sqrt((p * (1.0 - p) + z2 / (4.0 * n)) / n) / denom;
        return (Math.Clamp(center - half, 0.0, 1.0), Math.Clamp(center + half, 0.0, 1.0));
    }

    /// <summary>
    /// Bradley–Terry strengths via MM (minorization-maximization) iteration, initialized at 1 and
    /// normalized to mean 1 over the active contenders (those with at least one decisive game).
    /// Ties and both_bad games are ignored. Returns null when fewer than two contenders have
    /// decisive games or the iteration degenerates.
    /// </summary>
    private static Dictionary<string, double>? ComputeBradleyTerry(IReadOnlyList<string> presets, CriterionAccumulator acc)
    {
        var active = presets.Where(p =>
        {
            var s = acc.StatsFor(p);
            return s.Wins + s.Losses > 0;
        }).ToList();
        if (active.Count < 2) return null;
        foreach (var contender in active)
        {
            var stats = acc.StatsFor(contender);
            // A contender with only wins or only losses has no finite Bradley–Terry MLE
            // (complete separation); report null instead of an arbitrary boundary score.
            if (stats.Wins <= 0 || stats.Losses <= 0) return null;
        }

        var strength = active.ToDictionary(p => p, _ => 1.0, StringComparer.Ordinal);
        var converged = false;
        for (var iteration = 0; iteration < MaxPairIterations; iteration++)
        {
            var next = new Dictionary<string, double>(StringComparer.Ordinal);
            var valid = true;
            foreach (var contender in active)
            {
                double denom = 0;
                foreach (var opponent in active)
                {
                    if (string.Equals(contender, opponent, StringComparison.Ordinal)) continue;
                    var meetings = acc.DecisiveBetween(contender, opponent);
                    if (meetings <= 0) continue;
                    denom += meetings / (strength[contender] + strength[opponent]);
                }
                if (denom <= 0 || double.IsNaN(denom) || double.IsInfinity(denom))
                {
                    valid = false;
                    break;
                }
                var value = acc.StatsFor(contender).Wins / denom;
                if (double.IsNaN(value) || double.IsInfinity(value))
                {
                    valid = false;
                    break;
                }
                next[contender] = value;
            }
            if (!valid) return null;

            var sum = next.Values.Sum();
            if (sum <= 0 || double.IsNaN(sum) || double.IsInfinity(sum)) return null;
            var scale = active.Count / sum;
            var maxDiff = 0.0;
            foreach (var contender in active)
            {
                next[contender] *= scale;
                maxDiff = Math.Max(maxDiff, Math.Abs(next[contender] - strength[contender]));
            }
            strength = next;
            if (maxDiff < 1e-9)
            {
                converged = true;
                break;
            }
        }
        if (!converged) return null;
        foreach (var contender in active)
        {
            var value = strength[contender];
            if (double.IsNaN(value) || double.IsInfinity(value) || value < 0) return null;
        }
        return active.ToDictionary(p => p, p => strength[p], StringComparer.Ordinal);
    }

    // ------------------------------------------------------------------
    // Artifacts
    // ------------------------------------------------------------------

    public BenchmarkArtifactRef? GetArtifact(string evaluationId, string sampleId)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(_artifactRoot) ||
            !IsSafeSegment(evaluationId) || !IsSafeSegment(sampleId))
            return null;

        var sample = LoadSamples(evaluationId).FirstOrDefault(s => string.Equals(s.Id, sampleId, StringComparison.Ordinal));
        if (sample is null || string.IsNullOrWhiteSpace(sample.ArtifactFile)) return null;
        var fullPath = ResolveArtifactPath(sample.ArtifactFile, requireExisting: true);
        if (fullPath is null) return null;
        var ext = NormalizeExtension(Path.GetExtension(fullPath));
        if (!AllowedArtifactExtensions.Contains(ext)) return null;
        // Derive the content type from the validated extension; never trust arbitrary MIME text from JSON.
        var mime = MimeForExtension(ext);
        return new BenchmarkArtifactRef(sample.Id, fullPath, mime, Path.GetFileName(fullPath));
    }

    private string? ResolveArtifactPath(string relativeFile, bool requireExisting)
    {
        if (string.IsNullOrWhiteSpace(_artifactRoot)) return null;
        var raw = relativeFile.Trim();
        if (raw.Length == 0 || raw.Contains('\0') || Path.IsPathRooted(raw)) return null;
        var normalized = raw.Replace('\\', '/');
        if (normalized.Contains(':')) return null;
        foreach (var segment in normalized.Split('/'))
        {
            if (segment.Length == 0 || segment == "." || segment == "..") return null;
        }

        string rootFull;
        try { rootFull = Path.GetFullPath(_artifactRoot); }
        catch { return null; }
        var candidate = Path.Combine(rootFull, normalized.Replace('/', Path.DirectorySeparatorChar));
        string full;
        try { full = Path.GetFullPath(candidate); }
        catch { return null; }
        var prefix = rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(prefix, comparison)) return null;
        if (requireExisting && !File.Exists(full)) return null;
        return full;
    }

    // ------------------------------------------------------------------
    // Promotion
    // ------------------------------------------------------------------

    public BenchmarkPromoteResult PromoteSample(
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
        string? label)
    {
        if (!IsAvailable) return new(false, null, false, _warning ?? "Benchmark registry is unavailable.", null);
        if (request is null) return new(false, null, false, "Promotion request is required.", null);

        var caseId = request.CaseId?.Trim() ?? "";
        var subjectId = request.SubjectId?.Trim() ?? "";
        var runId = request.RunId?.Trim() ?? "";
        var presetName = request.PresetName?.Trim() ?? "";
        if (!IsSafeSegment(caseId)) return new(false, null, false, "Invalid case id.", null);
        if (!IsSafeSegment(subjectId)) return new(false, null, false, "Invalid subject id.", null);
        if (string.IsNullOrEmpty(runId)) return new(false, null, false, "runId is required.", null);
        if (string.IsNullOrEmpty(presetName)) return new(false, null, false, "Preset name is required for promotion.", null);

        var caseEntry = FindQualityCase(caseId);
        if (caseEntry is null) return new(false, null, false, $"Unknown quality case '{caseId}'.", null);
        if (!caseEntry.Info.Subjects.Any(s => string.Equals(s.Id, subjectId, StringComparison.Ordinal)))
            return new(false, null, false, $"Unknown subject '{subjectId}' for case '{caseId}'.", null);
        lock (_writeLock)
        {
            var samples = LoadSamples(caseId);
            var existing = samples.FirstOrDefault(s =>
                string.Equals(s.Evaluation, caseId, StringComparison.Ordinal) &&
                string.Equals(s.SourceKind, "playground", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(s.SourceRunId, runId, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                return new(
                    true,
                    existing.Id,
                    true,
                    $"Run {runId} was already promoted to sample {existing.Id}.",
                    existing.ArtifactSha256);
            }

            if (string.IsNullOrWhiteSpace(mediaSourcePath) || !File.Exists(mediaSourcePath))
                return new(false, null, false, "Source media file was not found.", null);
            if (string.IsNullOrWhiteSpace(_artifactRoot))
                return new(false, null, false, "Artifact root is not configured.", null);

            var mimeInput = NormalizeMime(originalMime);
            var genericMime = string.Equals(mimeInput, "application/octet-stream", StringComparison.OrdinalIgnoreCase);
            var mimeExt = mimeInput.Length > 0 && !genericMime ? ExtensionForMimeOrNull(mimeInput) : null;
            if (mimeInput.Length > 0 && !genericMime && mimeExt is null)
                return new(false, null, false, $"Unsupported media MIME type '{originalMime}'.", null);

            var pathExt = NormalizeExtension(Path.GetExtension(mediaSourcePath));
            string ext;
            if (pathExt.Length > 0 && AllowedArtifactExtensions.Contains(pathExt))
            {
                ext = pathExt;
                if (mimeExt is not null && !string.Equals(mimeExt, ext, StringComparison.OrdinalIgnoreCase))
                    return new(false, null, false, "Media MIME type does not match the file extension.", null);
            }
            else if (mimeExt is not null && AllowedArtifactExtensions.Contains(mimeExt))
            {
                ext = mimeExt;
            }
            else
            {
                return new(false, null, false, "Unsupported media extension or MIME type.", null);
            }
            ext = ext.ToLowerInvariant();
            var mime = !genericMime && mimeInput.Length > 0 ? mimeInput : MimeForExtension(ext);

            var samplesDir = Path.Combine(_rootPath, "evaluations", caseId, "samples");
            var existingIds = new HashSet<string>(samples.Select(s => s.Id), StringComparer.Ordinal);
            var baseId = BuildSampleId();
            var sampleId = baseId;
            var suffix = 2;
            while (true)
            {
                var sampleFile = Path.Combine(samplesDir, sampleId + ".json");
                var artifactFile = ResolveArtifactPath($"{caseId}/{sampleId}{ext}", requireExisting: false);
                var collides = existingIds.Contains(sampleId) ||
                               File.Exists(sampleFile) ||
                               (artifactFile is not null && File.Exists(artifactFile));
                if (!collides) break;
                sampleId = $"{baseId}-{suffix++}";
                if (suffix > 10000)
                    return new(false, null, false, "Could not allocate a unique sample id.", null);
            }
            if (!IsSafeSegment(sampleId))
                return new(false, null, false, "Generated sample id is invalid.", null);

            var artifactRel = $"{caseId}/{sampleId}{ext}";
            var artifactFull = ResolveArtifactPath(artifactRel, requireExisting: false);
            if (artifactFull is null)
                return new(false, null, false, "Could not resolve artifact destination.", null);

            string sha256;
            long copiedSize;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(artifactFull)!);
                (sha256, copiedSize) = CopyAndHash(mediaSourcePath, artifactFull);
            }
            catch (Exception ex)
            {
                return new(false, null, false, $"Could not archive media: {ex.Message}", null);
            }

            var created = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            var modelId = ResolveModelIdForPreset(presetName);
            var sample = new JsonObject
            {
                ["schema"] = 1,
                ["id"] = sampleId,
                ["evaluation"] = caseId,
                ["case"] = caseId,
                ["subject"] = subjectId,
                ["preset"] = presetName,
                ["created_utc"] = created,
            };
            if (!string.IsNullOrEmpty(modelId)) sample["model_id"] = modelId;
            if (!string.IsNullOrWhiteSpace(serverName)) sample["server"] = serverName.Trim();
            if (!string.IsNullOrWhiteSpace(engineName)) sample["engine"] = engineName.Trim();

            var source = new JsonObject
            {
                ["kind"] = "playground",
                ["run_id"] = runId,
            };
            if (!string.IsNullOrWhiteSpace(request.MediaId)) source["media_id"] = request.MediaId.Trim();
            if (!string.IsNullOrWhiteSpace(label)) source["label"] = label.Trim();
            sample["source"] = source;

            if (!string.IsNullOrWhiteSpace(prompt)) sample["prompt"] = prompt;
            if (!string.IsNullOrWhiteSpace(requestParams))
                sample["request"] = ParseJsonOrRaw(requestParams, "raw");
            if (!string.IsNullOrWhiteSpace(settingsSnapshot))
            {
                sample["settings"] = ParseJsonObjectOrWrapper(settingsSnapshot, "launch_command");
                sample["settings_hash"] = ComputeSettingsHash(settingsSnapshot);
            }

            var artifact = new JsonObject
            {
                ["file"] = artifactRel,
                ["mime"] = mime,
                ["size"] = copiedSize,
                ["sha256"] = sha256,
            };
            if (durationMs is { } dm) artifact["duration_ms"] = dm;
            if (sampleRate is { } sr) artifact["sample_rate"] = sr;
            if (channels is { } ch) artifact["channels"] = ch;
            sample["artifact"] = artifact;

            if (request.TotalMs is { } totalMs && double.IsFinite(totalMs))
                sample["performance"] = new JsonObject { ["total_ms"] = totalMs };
            sample["notes"] = request.Notes?.Trim() ?? "";

            var samplePath = Path.Combine(samplesDir, sampleId + ".json");
            var tempPath = samplePath + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                Directory.CreateDirectory(samplesDir);
                File.WriteAllText(tempPath, sample.ToJsonString(IndentedJson));
                File.Move(tempPath, samplePath, overwrite: false);
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                try { if (File.Exists(artifactFull)) File.Delete(artifactFull); } catch { }
                return new(false, null, false, $"Could not save promoted sample: {ex.Message}", null);
            }

            return new(true, sampleId, false, $"Promoted run {runId} to sample {sampleId}.", sha256);
        }
    }

    private static (string Sha256, long Size) CopyAndHash(string sourcePath, string destPath)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        FileStream? dest = null;
        var created = false;
        try
        {
            using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            dest = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                dest.Write(buffer, 0, read);
                sha.AppendData(buffer, 0, read);
                total += read;
            }
            dest.Flush(true);
        }
        catch
        {
            dest?.Dispose();
            if (created)
            {
                try { File.Delete(destPath); } catch { }
            }
            throw;
        }
        finally
        {
            dest?.Dispose();
        }
        return (Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), total);
    }

    public BenchmarkPromoteResult? FindPromotedSample(string evaluationId, string runId)
    {
        if (!IsAvailable || !IsSafeSegment(evaluationId) || string.IsNullOrWhiteSpace(runId)) return null;
        if (FindQualityCase(evaluationId) is null) return null;
        var existing = LoadSamples(evaluationId).FirstOrDefault(s =>
            string.Equals(s.Evaluation, evaluationId, StringComparison.Ordinal) &&
            string.Equals(s.SourceKind, "playground", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(s.SourceRunId, runId, StringComparison.OrdinalIgnoreCase));
        return existing is null
            ? null
            : new(true, existing.Id, true, $"Run {runId} was already promoted to sample {existing.Id}.", existing.ArtifactSha256);
    }

    private string? ResolveModelIdForPreset(string presetName)
    {
        foreach (var profile in LoadProfilesInternal())
        {
            if (profile.Presets.Any(p => string.Equals(p, presetName, StringComparison.OrdinalIgnoreCase)))
                return profile.Models.FirstOrDefault();
        }
        return null;
    }

    private static string BuildSampleId()
    {
        // Opaque IDs so blind pair/artifact payloads never reveal preset, model or subject names.
        return "s-" + Guid.NewGuid().ToString("N")[..16];
    }

    private static string ComputeSettingsHash(string snapshot)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(snapshot));
        return Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    private static JsonNode ParseJsonOrRaw(string raw, string fallbackKey)
    {
        try
        {
            var parsed = JsonNode.Parse(raw);
            if (parsed is not null) return parsed;
        }
        catch { }
        return new JsonObject { [fallbackKey] = raw };
    }

    private static JsonObject ParseJsonObjectOrWrapper(string raw, string fallbackKey)
    {
        try
        {
            var parsed = JsonNode.Parse(raw);
            if (parsed is JsonObject obj) return obj;
        }
        catch { }
        return new JsonObject { [fallbackKey] = raw };
    }

    // ------------------------------------------------------------------
    // Rater normalization / small helpers
    // ------------------------------------------------------------------

    /// <summary>Sanitizes a rater name into a safe, lowercase filename stem.</summary>
    public static string NormalizeRaterName(string? rater)
    {
        if (string.IsNullOrWhiteSpace(rater)) return "";
        var sb = new StringBuilder();
        var lastDash = false;
        foreach (var ch in rater.Trim().ToLowerInvariant())
        {
            var valid = (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_' || ch == '.';
            if (valid)
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash && sb.Length > 0)
            {
                sb.Append('-');
                lastDash = true;
            }
            if (sb.Length >= 64) break;
        }
        var result = sb.ToString().Trim('-', '.');
        return result is "." or ".." ? "" : result;
    }

    private static bool IsSafeSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128) return false;
        if (value is "." or "..") return false;
        foreach (var ch in value)
        {
            var ok = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') ||
                     (ch >= '0' && ch <= '9') || ch == '-' || ch == '_' || ch == '.';
            if (!ok) return false;
        }
        return true;
    }

    private static List<string> SafeEnumerateFiles(string dir, string pattern, SearchOption option)
    {
        try
        {
            if (!Directory.Exists(dir)) return [];
            return Directory.EnumerateFiles(dir, pattern, option)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static JsonObject? TryLoadObject(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return null;
            return JsonNode.Parse(text) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Str(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is not JsonValue value) return null;
        try
        {
            if (value.TryGetValue<string>(out var s)) return s;
            if (value.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            if (value.TryGetValue<double>(out var d) && double.IsFinite(d))
                return d.ToString(CultureInfo.InvariantCulture);
            if (value.TryGetValue<long>(out var l))
                return l.ToString(CultureInfo.InvariantCulture);
        }
        catch
        {
            // Wrong JSON kind for the requested conversion.
        }
        return null;
    }

    private static bool TryGetString(JsonValue value, out string? result)
    {
        try { return value.TryGetValue(out result); }
        catch { result = null; return false; }
    }

    private static bool GetBool(JsonObject? obj, string key, bool fallback)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null) return fallback;
        if (node is not JsonValue value) return fallback;
        try
        {
            if (value.TryGetValue<bool>(out var b)) return b;
            if (value.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed)) return parsed;
            if (value.TryGetValue<double>(out var d)) return d != 0;
        }
        catch
        {
            // Fall through to default.
        }
        return fallback;
    }

    private static double? GetDouble(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        return GetDoubleValue(node);
    }

    private static double? GetDoubleValue(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        try
        {
            if (node.GetValueKind() != JsonValueKind.Number) return null;
            if (value.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
            if (value.TryGetValue<long>(out var l)) return l;
        }
        catch
        {
            // Not a number.
        }
        return null;
    }

    private static IReadOnlyList<string> ReadStringList(JsonObject obj, string key)
    {
        var list = new List<string>();
        if (obj[key] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonValue value && TryGetString(value, out var s) && !string.IsNullOrWhiteSpace(s))
                    list.Add(s.Trim());
            }
        }
        return list;
    }

    private static string? ExtractSeed(JsonObject root)
    {
        if (ScalarString(root["seed"]) is { Length: > 0 } seed) return seed;
        if (root["request"] is JsonObject request && ScalarString(request["seed"]) is { Length: > 0 } requestSeed)
            return requestSeed;
        if (root["settings"] is JsonObject settings && ScalarString(settings["seed"]) is { Length: > 0 } settingsSeed)
            return settingsSeed;
        return null;
    }

    private static string? ScalarString(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        try
        {
            if (value.TryGetValue<string>(out var s)) return NullIfEmpty(s);
            if (value.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            if (value.TryGetValue<double>(out var d) && double.IsFinite(d))
                return d.ToString("R", CultureInfo.InvariantCulture);
            if (value.TryGetValue<long>(out var l))
                return l.ToString(CultureInfo.InvariantCulture);
        }
        catch
        {
            // Not a scalar stringifiable value.
        }
        return null;
    }

    private static string NormalizeExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return "";
        var ext = extension.Trim().ToLowerInvariant();
        return ext.StartsWith('.') ? ext : "." + ext;
    }

    private static string NormalizeMime(string? mime)
    {
        if (string.IsNullOrWhiteSpace(mime)) return "";
        return mime.Split(';', 2)[0].Trim().ToLowerInvariant();
    }

    private static string? ExtensionForMimeOrNull(string mime) =>
        ExtensionByMime.TryGetValue(mime, out var ext) ? ext : null;

    private static string MimeForExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return "application/octet-stream";
        var ext = NormalizeExtension(extension);
        return MimeByExtension.TryGetValue(ext, out var mime) ? mime : "application/octet-stream";
    }

    private static JsonObject StringMapToJson(IReadOnlyDictionary<string, string> map)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in map) obj[key] = value;
        return obj;
    }

    private static JsonObject DoubleMapToJson(IReadOnlyDictionary<string, double> map)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in map) obj[key] = value;
        return obj;
    }

    // ------------------------------------------------------------------
    // Internal records
    // ------------------------------------------------------------------

    private sealed record LoadedCase(BenchmarkCaseInfo Info, BenchmarkProtocolInfo Protocol);

    private sealed record LoadedSample(
        string Id,
        string Evaluation,
        string CaseId,
        string Subject,
        string Preset,
        string? ModelId,
        string? Server,
        string? Engine,
        string? CreatedUtc,
        string? ArtifactFile,
        string Mime,
        double? DurationMs,
        string? SourceKind,
        string? SourceRunId,
        string? SourceMediaId,
        string? SourceLabel,
        string? ArtifactSha256,
        string? Notes,
        string? Seed,
        string RawPath);

    private sealed record PairDef(
        string Id,
        string Subject,
        string SubjectLabel,
        LoadedSample First,
        LoadedSample Second,
        bool SeedMismatch);

    private sealed record LoadedRating(
        string Id,
        string Evaluation,
        string PairId,
        string Subject,
        string Rater,
        string TimestampUtc,
        string DisplayedA,
        string DisplayedB,
        Dictionary<string, string> Criteria,
        string Notes);

    private sealed class ContenderStats
    {
        public int Wins;
        public int Losses;
        public int Ties;
        public int BothBad;
    }

    private sealed class CriterionAccumulator
    {
        private readonly Dictionary<string, ContenderStats> _stats;
        private readonly Dictionary<string, Dictionary<string, int>> _wins = new(StringComparer.Ordinal);

        public CriterionAccumulator(IEnumerable<string> presets)
        {
            _stats = presets.ToDictionary(p => p, _ => new ContenderStats(), StringComparer.Ordinal);
        }

        public ContenderStats StatsFor(string preset) =>
            _stats.TryGetValue(preset, out var stats) ? stats : new ContenderStats();

        public void RecordWin(string winner, string loser)
        {
            if (string.Equals(winner, loser, StringComparison.Ordinal)) return;
            if (!_stats.TryGetValue(winner, out var winnerStats) || !_stats.TryGetValue(loser, out var loserStats)) return;
            winnerStats.Wins++;
            loserStats.Losses++;
            if (!_wins.TryGetValue(winner, out var row))
                _wins[winner] = row = new Dictionary<string, int>(StringComparer.Ordinal);
            row[loser] = row.GetValueOrDefault(loser) + 1;
        }

        public void RecordTie(string a, string b)
        {
            if (!_stats.TryGetValue(a, out var sa) || !_stats.TryGetValue(b, out var sb)) return;
            sa.Ties++;
            sb.Ties++;
        }

        public void RecordBothBad(string a, string b)
        {
            if (!_stats.TryGetValue(a, out var sa) || !_stats.TryGetValue(b, out var sb)) return;
            sa.BothBad++;
            sb.BothBad++;
        }

        public int WinsOf(string winner, string loser) =>
            _wins.TryGetValue(winner, out var row) ? row.GetValueOrDefault(loser) : 0;

        public int DecisiveBetween(string a, string b) => WinsOf(a, b) + WinsOf(b, a);
    }
}
