using LR.Core.Models;
using LR.Providers.LlamaCpp;

namespace LR.Core.Tests.Providers;

/// <summary>
/// The live-prefill feature needs llama.cpp's Prometheus endpoint, so the preset flag must reach
/// the launch arguments. False/null must not add the flag (the endpoint stays off).
/// </summary>
public class LlamaCppArgBuilderTests
{
    private static ModelPreset Preset(bool? metricsEndpoint) => new()
    {
        ModelPath = "model.gguf",
        MetricsEndpoint = metricsEndpoint,
    };

    [Fact]
    public void MetricsEnabled_AddsMetricsFlag()
    {
        var args = new LlamaCppArgBuilder().Build(Preset(true));

        Assert.Contains("--metrics", args);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public void MetricsDisabledOrUnset_DoesNotAddFlag(bool? metricsEndpoint)
    {
        var args = new LlamaCppArgBuilder().Build(Preset(metricsEndpoint));

        Assert.DoesNotContain("--metrics", args);
    }

    private static string? ArgValue(List<string> args, string flag)
    {
        var index = args.IndexOf(flag);
        Assert.True(index >= 0, $"Expected argument {flag} in [{string.Join(' ', args)}]");
        return index + 1 < args.Count ? args[index + 1] : null;
    }

    [Fact]
    public void SpecFleetFields_AreEmittedWithExpectedFlags()
    {
        var preset = new ModelPreset
        {
            ModelPath = "model.gguf",
            SpecType = "draft-dflash2",
            SpecDraftNMax = 7,
            SpecDraftSampling = "Probabilistic",
            SpecDraftNUBatch = 256,
            SpecDraftThreadsBatch = 8,
            SpecDefault = true,
            SpecNgramModNMatch = 24,
            SpecNgramModNMin = 16,
            SpecNgramModNMax = 64,
        };

        var args = new LlamaCppArgBuilder().Build(preset);

        Assert.Equal("draft-dflash2", ArgValue(args, "--spec-type"));
        Assert.Equal("7", ArgValue(args, "--spec-draft-n-max"));
        Assert.Equal("probabilistic", ArgValue(args, "--spec-draft-sampling"));
        Assert.Equal("256", ArgValue(args, "--spec-draft-n-ubatch"));
        Assert.Equal("8", ArgValue(args, "--spec-draft-threads-batch"));
        Assert.Contains("--spec-default", args);
        Assert.Equal("24", ArgValue(args, "--spec-ngram-mod-n-match"));
        Assert.Equal("16", ArgValue(args, "--spec-ngram-mod-n-min"));
        Assert.Equal("64", ArgValue(args, "--spec-ngram-mod-n-max"));
    }

    [Fact]
    public void SpecFleetFields_NullOrFalse_OmitAllNewFlags()
    {
        var preset = new ModelPreset
        {
            ModelPath = "model.gguf",
            SpecDefault = false,
        };

        var args = new LlamaCppArgBuilder().Build(preset);

        foreach (var flag in new[]
        {
            "--spec-draft-sampling", "--spec-draft-n-ubatch", "--spec-draft-threads-batch",
            "--spec-default", "--spec-ngram-mod-n-match", "--spec-ngram-mod-n-min", "--spec-ngram-mod-n-max",
        })
        {
            Assert.DoesNotContain(flag, args);
        }
    }

    [Theory]
    [InlineData("bogus")]
    [InlineData("greedy-typo")]
    public void InvalidSpecDraftSampling_IsIgnored(string sampling)
    {
        var preset = new ModelPreset { ModelPath = "model.gguf", SpecDraftSampling = sampling };

        var args = new LlamaCppArgBuilder().Build(preset);

        Assert.DoesNotContain("--spec-draft-sampling", args);
    }

    [Theory]
    [InlineData(" greedy ", "greedy")]
    [InlineData("PROBABILISTIC", "probabilistic")]
    public void SpecDraftSampling_IsTrimmedAndLowercased(string input, string expected)
    {
        var preset = new ModelPreset { ModelPath = "model.gguf", SpecDraftSampling = input };

        var args = new LlamaCppArgBuilder().Build(preset);

        Assert.Equal(expected, ArgValue(args, "--spec-draft-sampling"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveNgramModValues_AreIgnored(int value)
    {
        var preset = new ModelPreset
        {
            ModelPath = "model.gguf",
            SpecNgramModNMatch = value,
            SpecNgramModNMin = value,
            SpecNgramModNMax = value,
        };

        var args = new LlamaCppArgBuilder().Build(preset);

        Assert.DoesNotContain("--spec-ngram-mod-n-match", args);
        Assert.DoesNotContain("--spec-ngram-mod-n-min", args);
        Assert.DoesNotContain("--spec-ngram-mod-n-max", args);
    }
}
