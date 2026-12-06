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
}
