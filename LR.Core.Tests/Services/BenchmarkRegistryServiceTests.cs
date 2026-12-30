using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using LR.Core.Models.Benchmarks;
using LR.Core.Services;

namespace LR.Core.Tests.Services;

public sealed class BenchmarkRegistryServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _benchmarkRoot;
    private readonly string _artifactRoot;

    public BenchmarkRegistryServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "lr-benchmark-tests-" + Guid.NewGuid().ToString("N"));
        _benchmarkRoot = Path.Combine(_tempRoot, "benchmarks");
        _artifactRoot = Path.Combine(_benchmarkRoot, "artifacts");
        Directory.CreateDirectory(Path.Combine(_benchmarkRoot, "cases"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of the temp fixture.
        }
    }

    private BenchmarkRegistryService CreateService() => new(_benchmarkRoot, _artifactRoot);

    private void WriteJson(string relativePath, string json)
    {
        var path = Path.Combine(_benchmarkRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
    }

    private static JsonArray StringArray(params string[] values) =>
        new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    private void WriteQualityCase(string id = "music-quality-v1", bool allowTie = true, bool allowBothBad = true)
    {
        var allowTieJson = allowTie ? "true" : "false";
        var allowBothBadJson = allowBothBad ? "true" : "false";
        WriteJson("cases/music-quality/v1.json", $$"""
            {
              "schema": 1,
              "id": "{{id}}",
              "title": "Music quality: blind pairwise comparison",
              "kind": "quality",
              "modality": "audio",
              "task": "music",
              "description": "Blind A/B listening evaluation.",
              "subjects": [
                {
                  "id": "indie-pop-1",
                  "label": "Indie pop",
                  "request": { "text": "An English indie pop song", "lyrics": "la la" }
                },
                {
                  "id": "ambient-2",
                  "label": "Ambient",
                  "request": { "text": "An ambient track" }
                }
              ],
              "protocol": {
                "design": "pairwise-blind",
                "randomize_order": true,
                "allow_tie": {{allowTieJson}},
                "allow_both_bad": {{allowBothBadJson}},
                "criteria": [
                  { "id": "overall", "label": "Overall preference", "required": true },
                  { "id": "musicality", "label": "Musicality" },
                  { "id": "fidelity", "label": "Fidelity" }
                ]
              }
            }
            """);
    }

    private void WritePerformanceCase(string id = "agentic-coding-v1")
    {
        var root = new JsonObject
        {
            ["schema"] = 1,
            ["id"] = id,
            ["title"] = "Performance case " + id,
        };
        WriteJson($"cases/perf/{id}.json", root.ToJsonString());
    }

    private void WriteProfile(string id, string title, string[] presets, string[] models)
    {
        var root = new JsonObject
        {
            ["schema"] = 1,
            ["id"] = id,
            ["title"] = title,
            ["models"] = StringArray(models),
            ["presets"] = StringArray(presets),
            ["engines"] = StringArray("audio.cpp"),
            ["license"] = "CC BY-NC-SA 4.0",
            ["commercial_use"] = "Check license",
            ["status"] = "active",
            ["summary"] = "Summary for " + title,
            ["recommended_for"] = StringArray("music", "style"),
            ["avoid_for"] = StringArray("speech"),
            ["known_issues"] = StringArray("slow"),
            ["notes"] = "Notes for " + title,
            ["updated"] = "2026-12-30",
            ["evaluation_ids"] = StringArray("music-quality-v1"),
        };
        WriteJson($"profiles/{id}.json", root.ToJsonString());
    }

    private void WriteSample(
        string evaluationId,
        string sampleId,
        string subject,
        string preset,
        string? seed = null,
        string? artifactFile = null,
        string mime = "audio/wav",
        double? durationMs = 1000)
    {
        artifactFile ??= $"{evaluationId}/{sampleId}.wav";
        var artifactPath = Path.Combine(_artifactRoot, artifactFile.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(artifactPath)!);
        if (!File.Exists(artifactPath))
            File.WriteAllBytes(artifactPath, [1, 2, 3, 4]);

        var artifact = new JsonObject
        {
            ["file"] = artifactFile,
            ["mime"] = mime,
            ["size"] = 4,
            ["sha256"] = "00",
        };
        if (durationMs is { } duration) artifact["duration_ms"] = duration;

        var root = new JsonObject
        {
            ["schema"] = 1,
            ["id"] = sampleId,
            ["evaluation"] = evaluationId,
            ["case"] = evaluationId,
            ["subject"] = subject,
            ["preset"] = preset,
            ["model_id"] = "model-x",
            ["server"] = "Audio-4070",
            ["engine"] = "audio.cpp",
            ["created_utc"] = "2026-12-30T00:00:00Z",
            ["source"] = new JsonObject { ["kind"] = "playground", ["run_id"] = "run-" + sampleId },
            ["artifact"] = artifact,
            ["notes"] = "",
        };
        if (seed is not null) root["seed"] = seed;
        WriteJson($"evaluations/{evaluationId}/samples/{sampleId}.json", root.ToJsonString());
    }

    private static string ExpectedPairId(string evaluationId, string subject, string sampleId1, string sampleId2)
    {
        var ordered = string.CompareOrdinal(sampleId1, sampleId2) <= 0
            ? new[] { sampleId1, sampleId2 }
            : new[] { sampleId2, sampleId1 };
        var payload = $"{evaluationId}|{subject}|{ordered[0]}|{ordered[1]}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)), 0, 8).ToLowerInvariant();
    }

    private static bool ExpectedSwap(string normalizedRater, string pairId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{normalizedRater}|{pairId}"));
        return (hash[0] & 1) == 1;
    }

    [Fact]
    public void UnavailableRegistry_ReturnsEmptyStateWithoutThrowing()
    {
        var missing = Path.Combine(_tempRoot, "does-not-exist");
        var service = new BenchmarkRegistryService(missing, Path.Combine(missing, "artifacts"));

        Assert.False(service.IsAvailable);
        Assert.False(string.IsNullOrWhiteSpace(service.Warning));

        var overview = service.GetOverview();
        Assert.False(overview.Available);
        Assert.NotNull(overview.Warning);
        Assert.Empty(overview.Profiles);
        Assert.Empty(overview.Cases);
        Assert.Empty(overview.Runs);
        Assert.Empty(overview.Evaluations);
        Assert.Empty(service.GetCases());
        Assert.Empty(service.GetProfiles());
        Assert.Null(service.GetProfileForPreset("YuE2-Q8"));
        Assert.Empty(service.GetPairs("music-quality-v1", "marco"));
        Assert.Null(service.GetEvaluationDefinition("music-quality-v1"));
        Assert.Null(service.GetEvaluationInfo("music-quality-v1"));
        Assert.Null(service.GetEvaluationSummary("music-quality-v1"));
        Assert.Null(service.GetArtifact("music-quality-v1", "sample"));
        Assert.Empty(service.GetRatedPairIds("music-quality-v1", "marco"));

        var rating = service.AddRating("music-quality-v1", new BenchmarkRatingRequest());
        Assert.False(rating.Ok);

        var promote = service.PromoteSample(new BenchmarkPromoteRequest(), "", "", null, null, null, null, null, null, null, null, null, null, null);
        Assert.False(promote.Ok);
    }

    [Fact]
    public void Overview_ReadsProfilesCasesRunsAndSkipsMalformedFiles()
    {
        WriteQualityCase();
        WritePerformanceCase();
        WriteProfile("yue2-profile", "YuE2", ["YuE2-Q8"], ["yue2-model"]);
        WriteJson("profiles/broken.json", "{ not valid json");
        WriteJson("profiles/no-id.json", "{\"title\":\"No id\"}");

        var run = new JsonObject
        {
            ["schema"] = 1,
            ["run_id"] = "run-a",
            ["status"] = "legacy",
            ["case"] = new JsonObject { ["id"] = "agentic-coding-v1" },
            ["model"] = new JsonObject { ["id"] = "model-a" },
            ["engine"] = new JsonObject { ["name"] = "basalt-ada", ["version"] = "v1" },
            ["tests"] = new JsonObject
            {
                ["coding"] = new JsonObject
                {
                    ["prefill_tok_s"] = 1932.9,
                    ["completion_tokens"] = 512,
                    ["finish_reason"] = "length",
                    ["response_head"] = "text",
                    ["extra"] = new JsonArray(1, 2),
                },
                ["chat"] = new JsonObject { ["decode_tok_s"] = 62.4 },
            },
            ["notes"] = "first run",
        };
        WriteJson("results/2026-12-28/run-a.json", run.ToJsonString());
        WriteJson("results/bad.json", "{ not valid json");
        WriteJson("results/not-a-run.json", "{\"foo\":1}");

        var service = CreateService();
        var overview = service.GetOverview();

        Assert.True(overview.Available);
        Assert.Null(overview.Warning);
        Assert.Equal(Path.GetFullPath(_benchmarkRoot), overview.RootPath);
        Assert.Equal(Path.GetFullPath(_artifactRoot), service.ArtifactRoot);

        var profile = Assert.Single(overview.Profiles);
        Assert.Equal("yue2-profile", profile.Id);
        Assert.Equal("YuE2", profile.Title);
        Assert.Equal("CC BY-NC-SA 4.0", profile.License);
        Assert.Equal("Check license", profile.CommercialUse);
        Assert.Equal("active", profile.Status);
        Assert.Equal("Summary for YuE2", profile.Summary);
        Assert.Equal(new[] { "yue2-model" }, profile.Models);
        Assert.Equal(new[] { "YuE2-Q8" }, profile.Presets);
        Assert.Equal(new[] { "audio.cpp" }, profile.Engines);
        Assert.Equal(new[] { "music", "style" }, profile.RecommendedFor);
        Assert.Equal(new[] { "speech" }, profile.AvoidFor);
        Assert.Equal(new[] { "slow" }, profile.KnownIssues);
        Assert.Equal("Notes for YuE2", profile.Notes);
        Assert.Equal("2026-12-30", profile.Updated);
        Assert.Equal(new[] { "music-quality-v1" }, profile.EvaluationIds);
        Assert.Equal("yue2-profile", service.GetProfileForPreset("yue2-q8")?.Id);
        Assert.Null(service.GetProfileForPreset("unknown-preset"));
        Assert.Null(service.GetProfileForPreset(null));

        Assert.Equal(2, overview.Cases.Count);
        var qualityCase = overview.Cases.Single(c => c.Id == "music-quality-v1");
        Assert.Equal("quality", qualityCase.Kind);
        Assert.Equal("Music quality: blind pairwise comparison", qualityCase.Title);
        Assert.Equal("audio", qualityCase.Modality);
        Assert.Equal("music", qualityCase.Task);
        Assert.Equal("Blind A/B listening evaluation.", qualityCase.Description);
        Assert.Equal(2, qualityCase.Subjects.Count);
        Assert.Equal("indie-pop-1", qualityCase.Subjects[0].Id);
        Assert.Equal("Indie pop", qualityCase.Subjects[0].Label);
        var performanceCase = overview.Cases.Single(c => c.Id == "agentic-coding-v1");
        Assert.Equal("performance", performanceCase.Kind);
        Assert.Empty(performanceCase.Subjects);

        var runInfo = Assert.Single(overview.Runs);
        Assert.Equal("run-a", runInfo.RunId);
        Assert.Equal("legacy", runInfo.Status);
        Assert.Equal("agentic-coding-v1", runInfo.CaseId);
        Assert.Equal("model-a", runInfo.ModelId);
        Assert.Equal("basalt-ada", runInfo.Engine);
        Assert.Equal("v1", runInfo.EngineVersion);
        Assert.Null(runInfo.TimestampUtc);
        Assert.Equal("first run", runInfo.Notes);
        Assert.Equal(2, runInfo.TestCount);
        Assert.Equal(3, runInfo.Metrics.Count);
        Assert.Contains(runInfo.Metrics, m => m.Test == "coding" && m.Metric == "prefill_tok_s" && m.Value == 1932.9);
        Assert.Contains(runInfo.Metrics, m => m.Test == "coding" && m.Metric == "completion_tokens" && m.Value == 512);
        Assert.Contains(runInfo.Metrics, m => m.Test == "chat" && m.Metric == "decode_tok_s" && m.Value == 62.4);
        Assert.DoesNotContain(runInfo.Metrics, m => m.Metric is "finish_reason" or "response_head" or "extra");

        var evaluation = Assert.Single(overview.Evaluations);
        Assert.Equal("music-quality-v1", evaluation.Id);
        Assert.Equal("Music quality: blind pairwise comparison", evaluation.Title);
        Assert.Equal(2, evaluation.SubjectCount);
        Assert.Equal(0, evaluation.SampleCount);
        Assert.Equal(0, evaluation.PairCount);
        Assert.Equal(0, evaluation.RatingCount);
        Assert.Equal(0, evaluation.RaterCount);
        Assert.Null(evaluation.LastRatingUtc);
        Assert.NotNull(evaluation.Summary);
        Assert.Equal(3, evaluation.Summary!.Criteria.Count);
        Assert.All(evaluation.Summary.Criteria, c => Assert.Empty(c.Contenders));
    }

    [Fact]
    public void GetPairs_IsBlindDeterministicAndMatchesSeeds()
    {
        WriteQualityCase();
        WriteSample("music-quality-v1", "a-1", "indie-pop-1", "Preset-Alpha", seed: "1");
        WriteSample("music-quality-v1", "b-1", "indie-pop-1", "Preset-Beta", seed: "1");
        WriteSample("music-quality-v1", "b-2", "indie-pop-1", "Preset-Beta", seed: "2");
        WriteSample("music-quality-v1", "g-1", "indie-pop-1", "Preset-Gamma");
        WriteSample("music-quality-v1", "a-2", "ambient-2", "Preset-Alpha");
        WriteSample("music-quality-v1", "b-9", "ambient-2", "Preset-Beta");
        // Malformed / incomplete sample files are skipped defensively.
        WriteJson("evaluations/music-quality-v1/samples/broken.json", "{ nope");
        WriteJson("evaluations/music-quality-v1/samples/missing-preset.json",
            "{\"id\":\"nopreset\",\"evaluation\":\"music-quality-v1\",\"subject\":\"indie-pop-1\"}");

        var service = CreateService();
        var pairs = service.GetPairs("music-quality-v1", "marco");

        Assert.Equal(4, pairs.Count);
        Assert.Equal(4, pairs.Select(p => p.Id).Distinct().Count());

        var expectedPairs = new[]
        {
            (Subject: "indie-pop-1", Label: "Indie pop", Id: ExpectedPairId("music-quality-v1", "indie-pop-1", "a-1", "b-1"), First: "a-1", Second: "b-1"),
            (Subject: "indie-pop-1", Label: "Indie pop", Id: ExpectedPairId("music-quality-v1", "indie-pop-1", "a-1", "g-1"), First: "a-1", Second: "g-1"),
            (Subject: "indie-pop-1", Label: "Indie pop", Id: ExpectedPairId("music-quality-v1", "indie-pop-1", "b-1", "g-1"), First: "b-1", Second: "g-1"),
            (Subject: "ambient-2", Label: "Ambient", Id: ExpectedPairId("music-quality-v1", "ambient-2", "a-2", "b-9"), First: "a-2", Second: "b-9"),
        };

        foreach (var expected in expectedPairs)
        {
            var pair = pairs.Single(p => p.Id == expected.Id);
            Assert.Equal(expected.Subject, pair.Subject);
            Assert.Equal(expected.Label, pair.SubjectLabel);
            var swap = ExpectedSwap("marco", pair.Id);
            Assert.Equal(swap ? expected.Second : expected.First, pair.A.SampleId);
            Assert.Equal(swap ? expected.First : expected.Second, pair.B.SampleId);
            Assert.Equal($"/api/benchmarks/evaluations/music-quality-v1/artifacts/{pair.A.SampleId}", pair.A.Url);
            Assert.Equal($"/api/benchmarks/evaluations/music-quality-v1/artifacts/{pair.B.SampleId}", pair.B.Url);
            Assert.Equal("audio/wav", pair.A.Mime);
            Assert.Equal(1000.0, pair.A.DurationMs ?? -1);
        }
        Assert.DoesNotContain(pairs, p => p.A.SampleId == "b-2" || p.B.SampleId == "b-2");

        // Blind: the pair payload carries no preset/model/engine names or metadata.
        var json = JsonSerializer.Serialize(pairs, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("Preset-Alpha", json);
        Assert.DoesNotContain("Preset-Beta", json);
        Assert.DoesNotContain("Preset-Gamma", json);
        Assert.DoesNotContain("model-x", json);
        Assert.DoesNotContain("Audio-4070", json);
        Assert.DoesNotContain("audio.cpp", json);
        var nodes = JsonNode.Parse(json)!.AsArray();
        var firstPair = nodes[0]!.AsObject();
        Assert.True(firstPair.ContainsKey("id"));
        Assert.True(firstPair.ContainsKey("subject"));
        Assert.True(firstPair.ContainsKey("subjectLabel"));
        Assert.True(firstPair.ContainsKey("a"));
        Assert.True(firstPair.ContainsKey("b"));
        Assert.False(firstPair.ContainsKey("preset"));
        Assert.False(firstPair.ContainsKey("model"));
        Assert.False(firstPair.ContainsKey("engine"));
        var aNode = firstPair["a"]!.AsObject();
        Assert.True(aNode.ContainsKey("sampleId"));
        Assert.True(aNode.ContainsKey("url"));
        Assert.True(aNode.ContainsKey("mime"));
        Assert.False(aNode.ContainsKey("preset"));

        // Deterministic for the same rater.
        var again = service.GetPairs("music-quality-v1", "marco");
        Assert.Equal(
            pairs.Select(p => (p.Id, p.A.SampleId, p.B.SampleId)),
            again.Select(p => (p.Id, p.A.SampleId, p.B.SampleId)));

        // Display order follows SHA-256(rater|pairId) and varies with the rater.
        var alice = service.GetPairs("music-quality-v1", "alice");
        foreach (var expected in expectedPairs)
        {
            var pair = alice.Single(p => p.Id == expected.Id);
            var swap = ExpectedSwap("alice", pair.Id);
            Assert.Equal(swap ? expected.Second : expected.First, pair.A.SampleId);
            Assert.Equal(swap ? expected.First : expected.Second, pair.B.SampleId);
        }
        var baseSignature = string.Join("|", pairs.Select(p => p.A.SampleId + ":" + p.B.SampleId));
        var foundDifferentOrder = false;
        for (var i = 0; i < 25 && !foundDifferentOrder; i++)
        {
            var other = service.GetPairs("music-quality-v1", "rater-" + i);
            var signature = string.Join("|", other.Select(p => p.A.SampleId + ":" + p.B.SampleId));
            if (!string.Equals(signature, baseSignature, StringComparison.Ordinal))
                foundDifferentOrder = true;
        }
        Assert.True(foundDifferentOrder);
    }

    [Fact]
    public void AddRating_AppendsValidatedJsonlAndRejectsInvalidInputs()
    {
        WriteQualityCase();
        WriteSample("music-quality-v1", "s-a-1", "indie-pop-1", "Preset-Alpha");
        WriteSample("music-quality-v1", "s-b-1", "indie-pop-1", "Preset-Beta");
        var service = CreateService();
        var pair = Assert.Single(service.GetPairs("music-quality-v1", "marco"));

        var request = new BenchmarkRatingRequest
        {
            PairId = pair.Id,
            Subject = pair.Subject,
            Rater = "Marco",
            DisplayedA = pair.A.SampleId,
            DisplayedB = pair.B.SampleId,
            Criteria = new Dictionary<string, string>
            {
                ["overall"] = "a",
                ["musicality"] = "tie",
                ["fidelity"] = "b",
            },
            Notes = "  nice  ",
            ListenMs = new Dictionary<string, double> { ["a"] = 1234, ["b"] = 1000 },
        };
        var result = service.AddRating("music-quality-v1", request);
        Assert.True(result.Ok, result.Message);
        Assert.False(string.IsNullOrWhiteSpace(result.RatingId));

        var ratingsDir = Path.Combine(_benchmarkRoot, "evaluations", "music-quality-v1", "ratings");
        var file = Path.Combine(ratingsDir, "marco.jsonl");
        Assert.True(File.Exists(file));
        var line = Assert.Single(File.ReadAllLines(file));
        var json = JsonNode.Parse(line)!.AsObject();
        Assert.Equal(1, json["schema"]!.GetValue<int>());
        Assert.Equal(result.RatingId, json["id"]!.GetValue<string>());
        Assert.Equal("music-quality-v1", json["evaluation"]!.GetValue<string>());
        Assert.Equal(pair.Id, json["pair_id"]!.GetValue<string>());
        Assert.Equal(pair.Subject, json["subject"]!.GetValue<string>());
        Assert.Equal("marco", json["rater"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(json["timestamp_utc"]!.GetValue<string>()));
        Assert.Equal(pair.A.SampleId, json["displayed_a"]!.GetValue<string>());
        Assert.Equal(pair.B.SampleId, json["displayed_b"]!.GetValue<string>());
        var criteria = json["criteria"]!.AsObject();
        Assert.Equal("a", criteria["overall"]!.GetValue<string>());
        Assert.Equal("tie", criteria["musicality"]!.GetValue<string>());
        Assert.Equal("b", criteria["fidelity"]!.GetValue<string>());
        Assert.Equal("nice", json["notes"]!.GetValue<string>());
        var listen = json["listen_ms"]!.AsObject();
        Assert.Equal(1234.0, listen["a"]!.GetValue<double>());
        Assert.Equal(1000.0, listen["b"]!.GetValue<double>());

        BenchmarkRatingRequest Make(Dictionary<string, string> criteriaValues, string rater = "marco",
            string? displayedA = null, string? displayedB = null, string pairId = "") => new()
        {
            PairId = string.IsNullOrEmpty(pairId) ? pair.Id : pairId,
            Subject = pair.Subject,
            Rater = rater,
            DisplayedA = displayedA ?? pair.A.SampleId,
            DisplayedB = displayedB ?? pair.B.SampleId,
            Criteria = criteriaValues,
        };

        var unknownCriterion = service.AddRating("music-quality-v1",
            Make(new Dictionary<string, string> { ["overall"] = "a", ["bogus"] = "a" }));
        Assert.False(unknownCriterion.Ok);
        Assert.Contains("Unknown criterion", unknownCriterion.Message);

        var missingOverall = service.AddRating("music-quality-v1",
            Make(new Dictionary<string, string> { ["musicality"] = "a" }));
        Assert.False(missingOverall.Ok);
        Assert.Contains("overall", missingOverall.Message);

        var badValue = service.AddRating("music-quality-v1",
            Make(new Dictionary<string, string> { ["overall"] = "maybe" }));
        Assert.False(badValue.Ok);
        Assert.Contains("Invalid value", badValue.Message);

        var badDisplayed = service.AddRating("music-quality-v1",
            Make(new Dictionary<string, string> { ["overall"] = "a" }, displayedB: "not-a-pair-sample"));
        Assert.False(badDisplayed.Ok);

        var unknownPair = service.AddRating("music-quality-v1",
            Make(new Dictionary<string, string> { ["overall"] = "a" }, pairId: "deadbeefdeadbeef"));
        Assert.False(unknownPair.Ok);

        var emptyRater = service.AddRating("music-quality-v1",
            Make(new Dictionary<string, string> { ["overall"] = "a" }, rater: "  "));
        Assert.False(emptyRater.Ok);

        var badSubject = service.AddRating("music-quality-v1", new BenchmarkRatingRequest
        {
            PairId = pair.Id,
            Subject = "ambient-2",
            Rater = "marco",
            DisplayedA = pair.A.SampleId,
            DisplayedB = pair.B.SampleId,
            Criteria = new Dictionary<string, string> { ["overall"] = "a" },
        });
        Assert.False(badSubject.Ok);

        Assert.Single(File.ReadAllLines(file));

        var alicePair = Assert.Single(service.GetPairs("music-quality-v1", "alice"));
        var aliceResult = service.AddRating("music-quality-v1", new BenchmarkRatingRequest
        {
            PairId = alicePair.Id,
            Rater = "alice",
            DisplayedA = alicePair.A.SampleId,
            DisplayedB = alicePair.B.SampleId,
            Criteria = new Dictionary<string, string> { ["overall"] = "b" },
        });
        Assert.True(aliceResult.Ok, aliceResult.Message);
        Assert.True(File.Exists(Path.Combine(ratingsDir, "alice.jsonl")));
        Assert.Single(File.ReadAllLines(file));

        Assert.Equal(pair.Id, Assert.Single(service.GetRatedPairIds("music-quality-v1", "marco")));
        Assert.Equal(pair.Id, Assert.Single(service.GetRatedPairIds("music-quality-v1", "Marco")));
        Assert.Equal(pair.Id, Assert.Single(service.GetRatedPairIds("music-quality-v1", "alice")));
    }

    [Fact]
    public void AddRating_EnforcesEvaluationProtocolFlags()
    {
        WriteQualityCase("strict-eval", allowTie: false, allowBothBad: false);
        WriteSample("strict-eval", "s-x", "indie-pop-1", "Preset-Alpha");
        WriteSample("strict-eval", "s-y", "indie-pop-1", "Preset-Beta");
        var service = CreateService();
        var pair = Assert.Single(service.GetPairs("strict-eval", "marco"));

        BenchmarkRatingRequest Make(string value) => new()
        {
            PairId = pair.Id,
            Rater = "marco",
            DisplayedA = pair.A.SampleId,
            DisplayedB = pair.B.SampleId,
            Criteria = new Dictionary<string, string> { ["overall"] = value },
        };

        Assert.False(service.AddRating("strict-eval", Make("tie")).Ok);
        Assert.False(service.AddRating("strict-eval", Make("both_bad")).Ok);
        Assert.True(service.AddRating("strict-eval", Make("a")).Ok);
    }

    [Fact]
    public void Summary_ComputesWinRatesWilsonAndBradleyTerry()
    {
        WriteQualityCase();
        WriteSample("music-quality-v1", "a-sample", "indie-pop-1", "Preset-A");
        WriteSample("music-quality-v1", "b-sample", "indie-pop-1", "Preset-B");
        WriteJson("evaluations/music-quality-v1/ratings/broken.jsonl", "{ not json\n{}\n");

        var service = CreateService();
        var presetBySample = new Dictionary<string, string>
        {
            ["a-sample"] = "Preset-A",
            ["b-sample"] = "Preset-B",
        };

        void Rate(string rater, string overallWinner, string? musicality)
        {
            var pair = Assert.Single(service.GetPairs("music-quality-v1", rater));
            string Choice(string winner) => presetBySample[pair.A.SampleId] == winner ? "a" : "b";
            var criteria = new Dictionary<string, string> { ["overall"] = Choice(overallWinner) };
            if (musicality is "tie" or "both_bad")
                criteria["musicality"] = musicality;
            else if (musicality is not null)
                criteria["musicality"] = Choice(musicality);
            var result = service.AddRating("music-quality-v1", new BenchmarkRatingRequest
            {
                PairId = pair.Id,
                Subject = pair.Subject,
                Rater = rater,
                DisplayedA = pair.A.SampleId,
                DisplayedB = pair.B.SampleId,
                Criteria = criteria,
            });
            Assert.True(result.Ok, result.Message);
        }

        Rate("r1", "Preset-A", "tie");
        Rate("r2", "Preset-A", "tie");
        Rate("r3", "Preset-A", "both_bad");
        Rate("r4", "Preset-B", "Preset-A");

        var summary = service.GetEvaluationSummary("music-quality-v1");
        Assert.NotNull(summary);
        Assert.Equal("music-quality-v1", summary!.EvaluationId);
        Assert.Equal(1, summary.PairCount);
        Assert.Equal(4, summary.RatingCount);
        Assert.Equal(3, summary.Criteria.Count);

        var overall = summary.Criteria.Single(c => c.Id == "overall");
        Assert.Equal("Overall preference", overall.Label);
        Assert.Equal(2, overall.Contenders.Count);
        var a = overall.Contenders.Single(c => c.Preset == "Preset-A");
        var b = overall.Contenders.Single(c => c.Preset == "Preset-B");
        Assert.Equal(3, a.Wins);
        Assert.Equal(1, a.Losses);
        Assert.Equal(0, a.Ties);
        Assert.Equal(0, a.BothBad);
        Assert.Equal(1, b.Wins);
        Assert.Equal(3, b.Losses);
        Assert.Equal(0.75, a.WinRate!.Value, 6);
        Assert.Equal(0.25, b.WinRate!.Value, 6);
        Assert.NotNull(a.WinRateCiLow);
        Assert.NotNull(a.WinRateCiHigh);
        Assert.InRange(a.WinRateCiLow!.Value, 0.295, 0.305);
        Assert.InRange(a.WinRateCiHigh!.Value, 0.95, 0.96);
        Assert.NotNull(b.WinRateCiLow);
        Assert.NotNull(b.WinRateCiHigh);
        Assert.InRange(b.WinRateCiLow!.Value, 0.04, 0.05);
        Assert.InRange(b.WinRateCiHigh!.Value, 0.695, 0.705);
        Assert.Equal(1.5, a.BradleyTerry!.Value, 3);
        Assert.Equal(0.5, b.BradleyTerry!.Value, 3);

        var musicality = summary.Criteria.Single(c => c.Id == "musicality");
        var musicalityA = musicality.Contenders.Single(c => c.Preset == "Preset-A");
        var musicalityB = musicality.Contenders.Single(c => c.Preset == "Preset-B");
        Assert.Equal(1, musicalityA.Wins);
        Assert.Equal(0, musicalityA.Losses);
        Assert.Equal(2, musicalityA.Ties);
        Assert.Equal(1, musicalityA.BothBad);
        Assert.Equal(0, musicalityB.Wins);
        Assert.Equal(1, musicalityB.Losses);
        Assert.Equal(2, musicalityB.Ties);
        Assert.Equal(1, musicalityB.BothBad);
        Assert.Equal(1.0, musicalityA.WinRate!.Value, 6);
        Assert.Equal(0.0, musicalityB.WinRate!.Value, 6);
        Assert.Null(musicalityA.BradleyTerry);
        Assert.Null(musicalityB.BradleyTerry);

        var fidelity = summary.Criteria.Single(c => c.Id == "fidelity");
        Assert.All(fidelity.Contenders, contender =>
        {
            Assert.Equal(0, contender.Wins);
            Assert.Equal(0, contender.Losses);
            Assert.Equal(0, contender.Ties);
            Assert.Equal(0, contender.BothBad);
            Assert.Null(contender.WinRate);
            Assert.Null(contender.WinRateCiLow);
            Assert.Null(contender.WinRateCiHigh);
            Assert.Null(contender.BradleyTerry);
        });

        var info = service.GetEvaluationInfo("music-quality-v1");
        Assert.NotNull(info);
        Assert.Equal(2, info!.SampleCount);
        Assert.Equal(1, info.PairCount);
        Assert.Equal(4, info.RatingCount);
        Assert.Equal(4, info.RaterCount);
        Assert.Equal(2, info.SubjectCount);
        Assert.False(string.IsNullOrWhiteSpace(info.LastRatingUtc));
        Assert.NotNull(info.Summary);
        Assert.Equal(4, info.Summary!.RatingCount);
        Assert.Equal(3, info.Summary.Criteria.Count);

        var overviewEvaluation = Assert.Single(service.GetOverview().Evaluations);
        Assert.Equal(4, overviewEvaluation.RatingCount);
        Assert.Equal(4, overviewEvaluation.RaterCount);
        Assert.Equal(2, overviewEvaluation.SampleCount);
        Assert.NotNull(overviewEvaluation.Summary);
        Assert.Equal(3, overviewEvaluation.Summary!.Criteria.Count);
    }

    [Fact]
    public void GetArtifact_ResolvesSafelyAndRejectsPathTraversal()
    {
        WriteQualityCase();
        WriteSample("music-quality-v1", "safe-sample", "indie-pop-1", "Preset-Alpha",
            artifactFile: "music-quality-v1/safe.wav");

        var outsidePath = Path.Combine(_tempRoot, "outside.txt");
        File.WriteAllText(outsidePath, "secret");

        void WriteRawSample(string id, string artifactFile)
        {
            var root = new JsonObject
            {
                ["schema"] = 1,
                ["id"] = id,
                ["evaluation"] = "music-quality-v1",
                ["case"] = "music-quality-v1",
                ["subject"] = "indie-pop-1",
                ["preset"] = "Preset-Alpha",
                ["artifact"] = new JsonObject { ["file"] = artifactFile, ["mime"] = "text/plain" },
            };
            WriteJson($"evaluations/music-quality-v1/samples/{id}.json", root.ToJsonString());
        }

        WriteRawSample("escape-dotdot", "../../outside.txt");
        WriteRawSample("escape-backslash", "..\\..\\outside.txt");
        WriteRawSample("escape-absolute", outsidePath);
        WriteRawSample("missing-file", "music-quality-v1/missing.wav");

        var service = CreateService();
        var artifact = service.GetArtifact("music-quality-v1", "safe-sample");
        Assert.NotNull(artifact);
        Assert.Equal(Path.GetFullPath(Path.Combine(_artifactRoot, "music-quality-v1", "safe.wav")), artifact!.FilePath);
        Assert.Equal("audio/wav", artifact.Mime);
        Assert.Equal("safe.wav", artifact.FileName);

        Assert.Null(service.GetArtifact("music-quality-v1", "escape-dotdot"));
        Assert.Null(service.GetArtifact("music-quality-v1", "escape-backslash"));
        Assert.Null(service.GetArtifact("music-quality-v1", "escape-absolute"));
        Assert.Null(service.GetArtifact("music-quality-v1", "missing-file"));
        Assert.Null(service.GetArtifact("../music-quality-v1", "safe-sample"));
        Assert.Null(service.GetArtifact("music-quality-v1", "../samples/safe-sample"));
        Assert.Null(service.GetArtifact("music-quality-v1", "unknown-sample"));
        Assert.Null(service.GetArtifact("", "safe-sample"));
    }

    [Fact]
    public void PromoteSample_CopiesArtifactWritesSampleAndHandlesDuplicatesAndCollisions()
    {
        WriteQualityCase();
        WriteProfile("yue2-profile", "YuE2 v2", ["YuE2-Q8"], ["yue2-model"]);
        WritePerformanceCase("perf-case");

        var service = CreateService();
        var sourceDir = Path.Combine(_tempRoot, "source");
        Directory.CreateDirectory(sourceDir);
        var sourcePath = Path.Combine(sourceDir, "run.wav");
        var bytes = Encoding.UTF8.GetBytes("RIFF-fake-wav-payload");
        File.WriteAllBytes(sourcePath, bytes);
        var expectedSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        var request = new BenchmarkPromoteRequest
        {
            RunId = "6f69f285-1111-2222-3333-444455556666",
            CaseId = "music-quality-v1",
            SubjectId = "indie-pop-1",
            PresetName = "YuE2-Q8",
            MediaId = "media-1",
            TotalMs = 114478.0,
            Notes = "  first take  ",
        };
        var result = service.PromoteSample(
            request,
            sourcePath,
            "audio/wav",
            null,
            141879,
            48000,
            2,
            "audio.cpp",
            "Audio-4070",
            "yue2.gguf",
            "--ctx 4096",
            "{\"temperature\":0.9}",
            "make a song",
            "bench/take1");

        Assert.True(result.Ok, result.Message);
        Assert.False(result.AlreadyPromoted);
        Assert.NotNull(result.SampleId);
        Assert.Matches("^s-[0-9a-f]{16}$", result.SampleId!);
        Assert.DoesNotContain("yue2", result.SampleId!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("indie", result.SampleId!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(expectedSha, result.ArtifactSha256);
        Assert.True(File.Exists(sourcePath));
        Assert.Equal(result.SampleId, service.FindPromotedSample("music-quality-v1", request.RunId)?.SampleId);
        Assert.Null(service.FindPromotedSample("music-quality-v1", "unknown-run"));

        var samplePath = Path.Combine(_benchmarkRoot, "evaluations", "music-quality-v1", "samples", result.SampleId + ".json");
        Assert.True(File.Exists(samplePath));
        var sample = JsonNode.Parse(File.ReadAllText(samplePath))!.AsObject();
        Assert.Equal(1, sample["schema"]!.GetValue<int>());
        Assert.Equal(result.SampleId, sample["id"]!.GetValue<string>());
        Assert.Equal("music-quality-v1", sample["evaluation"]!.GetValue<string>());
        Assert.Equal("music-quality-v1", sample["case"]!.GetValue<string>());
        Assert.Equal("indie-pop-1", sample["subject"]!.GetValue<string>());
        Assert.Equal("YuE2-Q8", sample["preset"]!.GetValue<string>());
        Assert.Equal("yue2-model", sample["model_id"]!.GetValue<string>());
        Assert.Equal("Audio-4070", sample["server"]!.GetValue<string>());
        Assert.Equal("audio.cpp", sample["engine"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(sample["created_utc"]!.GetValue<string>()));
        var sourceNode = sample["source"]!.AsObject();
        Assert.Equal("playground", sourceNode["kind"]!.GetValue<string>());
        Assert.Equal(request.RunId, sourceNode["run_id"]!.GetValue<string>());
        Assert.Equal("media-1", sourceNode["media_id"]!.GetValue<string>());
        Assert.Equal("bench/take1", sourceNode["label"]!.GetValue<string>());
        Assert.Equal("make a song", sample["prompt"]!.GetValue<string>());
        Assert.Equal(0.9, sample["request"]!["temperature"]!.GetValue<double>(), 6);
        Assert.Equal("--ctx 4096", sample["settings"]!["launch_command"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(sample["settings_hash"]!.GetValue<string>()));
        var artifact = sample["artifact"]!.AsObject();
        var expectedArtifactRel = $"music-quality-v1/{result.SampleId}.wav";
        Assert.Equal(expectedArtifactRel, artifact["file"]!.GetValue<string>());
        Assert.Equal("audio/wav", artifact["mime"]!.GetValue<string>());
        Assert.Equal((long)bytes.Length, artifact["size"]!.GetValue<long>());
        Assert.Equal(expectedSha, artifact["sha256"]!.GetValue<string>());
        Assert.Equal(141879, artifact["duration_ms"]!.GetValue<int>());
        Assert.Equal(48000, artifact["sample_rate"]!.GetValue<int>());
        Assert.Equal(2, artifact["channels"]!.GetValue<int>());
        Assert.Equal(114478.0, sample["performance"]!["total_ms"]!.GetValue<double>(), 3);
        Assert.Equal("first take", sample["notes"]!.GetValue<string>());

        var copiedPath = Path.Combine(_artifactRoot, "music-quality-v1", result.SampleId + ".wav");
        Assert.True(File.Exists(copiedPath));
        Assert.Equal(bytes, File.ReadAllBytes(copiedPath));
        var artifactRef = service.GetArtifact("music-quality-v1", result.SampleId!);
        Assert.NotNull(artifactRef);
        Assert.Equal(Path.GetFullPath(copiedPath), artifactRef!.FilePath);
        Assert.Equal("audio/wav", artifactRef.Mime);

        // Re-promoting the same run returns the existing sample and appends nothing.
        var duplicate = service.PromoteSample(
            request, sourcePath, "audio/wav", null, 141879, 48000, 2, "audio.cpp", "Audio-4070",
            "yue2.gguf", "--ctx 4096", "{\"temperature\":0.9}", "make a song", "bench/take1");
        Assert.True(duplicate.Ok, duplicate.Message);
        Assert.True(duplicate.AlreadyPromoted);
        Assert.Equal(result.SampleId, duplicate.SampleId);
        Assert.Equal(expectedSha, duplicate.ArtifactSha256);
        var samplesDir = Path.Combine(_benchmarkRoot, "evaluations", "music-quality-v1", "samples");
        Assert.Single(Directory.GetFiles(samplesDir, "*.json"));

        // A different run gets its own opaque sample id (no preset/subject leak).
        var secondRequest = new BenchmarkPromoteRequest
        {
            RunId = "6f69f285-aaaa-bbbb-cccc-ddddeeeeffff",
            CaseId = "music-quality-v1",
            SubjectId = "indie-pop-1",
            PresetName = "YuE2-Q8",
        };
        var second = service.PromoteSample(
            secondRequest, sourcePath, "audio/wav", null, 1000, null, null, "audio.cpp", "Audio-4070",
            null, null, null, null, null);
        Assert.True(second.Ok, second.Message);
        Assert.False(second.AlreadyPromoted);
        Assert.NotNull(second.SampleId);
        Assert.NotEqual(result.SampleId, second.SampleId);
        Assert.Matches("^s-[0-9a-f]{16}$", second.SampleId!);
        Assert.DoesNotContain("yue2", second.SampleId!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, Directory.GetFiles(samplesDir, "*.json").Length);
        Assert.Equal(2, service.GetEvaluationInfo("music-quality-v1")!.SampleCount);

        BenchmarkPromoteResult Promote(BenchmarkPromoteRequest promoteRequest, string? source = null, string mime = "audio/wav") =>
            service.PromoteSample(promoteRequest, source ?? sourcePath, mime, null, null, null, null,
                "audio.cpp", "Audio-4070", null, null, null, null, null);

        Assert.False(Promote(new BenchmarkPromoteRequest
        {
            RunId = "run-1", CaseId = "perf-case", SubjectId = "indie-pop-1", PresetName = "YuE2-Q8",
        }).Ok);
        Assert.False(Promote(new BenchmarkPromoteRequest
        {
            RunId = "run-2", CaseId = "music-quality-v1", SubjectId = "missing-subject", PresetName = "YuE2-Q8",
        }).Ok);
        Assert.False(Promote(new BenchmarkPromoteRequest
        {
            RunId = "run-3", CaseId = "music-quality-v1", SubjectId = "indie-pop-1", PresetName = "YuE2-Q8",
        }, Path.Combine(sourceDir, "nope.wav")).Ok);
        Assert.False(Promote(new BenchmarkPromoteRequest
        {
            RunId = "run-4", CaseId = "music-quality-v1", SubjectId = "indie-pop-1",
        }).Ok);
        Assert.False(Promote(new BenchmarkPromoteRequest
        {
            RunId = "run-5", CaseId = "../music-quality-v1", SubjectId = "indie-pop-1", PresetName = "YuE2-Q8",
        }).Ok);

        var mimeMismatch = Promote(new BenchmarkPromoteRequest
        {
            RunId = "run-6", CaseId = "music-quality-v1", SubjectId = "indie-pop-1", PresetName = "YuE2-Q8",
        }, sourcePath, "audio/mpeg");
        Assert.False(mimeMismatch.Ok);
        Assert.Contains("MIME", mimeMismatch.Message);

        var unsupportedMime = Promote(new BenchmarkPromoteRequest
        {
            RunId = "run-7", CaseId = "music-quality-v1", SubjectId = "indie-pop-1", PresetName = "YuE2-Q8",
        }, sourcePath, "application/x-msdownload");
        Assert.False(unsupportedMime.Ok);

        Assert.Equal(2, Directory.GetFiles(samplesDir, "*.json").Length);
    }
}
