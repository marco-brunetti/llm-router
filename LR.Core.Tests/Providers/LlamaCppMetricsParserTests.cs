using LR.Providers.LlamaCpp;

namespace LR.Core.Tests.Providers;

/// <summary>
/// Guards the parser for llama.cpp's Prometheus text <c>/metrics</c>: the dashboard derives the
/// live prefill rate from the cumulative prompt-token counter, so missing, malformed or negative
/// samples must never become a fabricated value.
/// </summary>
public class LlamaCppMetricsParserTests
{
    private const string SampleMetrics = """
        # HELP llamacpp:prompt_tokens_total Number of prompt tokens processed.
        # TYPE llamacpp:prompt_tokens_total counter
        llamacpp:prompt_tokens_total 1200
        # HELP llamacpp:tokens_predicted_total Number of tokens generated.
        # TYPE llamacpp:tokens_predicted_total counter
        llamacpp:tokens_predicted_total 340
        # HELP llamacpp:requests_processing Number of requests processing.
        # TYPE llamacpp:requests_processing gauge
        llamacpp:requests_processing 1
        # HELP llamacpp:kv_cache_tokens KV cache tokens.
        # TYPE llamacpp:kv_cache_tokens gauge
        llamacpp:kv_cache_tokens 4096
        """;

    [Fact]
    public void SamplePayload_ReadsTheCounters()
    {
        var metrics = LlamaCppMetricsParser.Parse(SampleMetrics);

        Assert.True(metrics.Parsed);
        Assert.Equal(1200, metrics.PromptTokensTotal!.Value, precision: 6);
        Assert.Equal(340, metrics.TokensPredictedTotal!.Value, precision: 6);
        Assert.Equal(1, metrics.RequestsProcessing);
    }

    [Theory]
    [InlineData("llamacpp:prompt_tokens_total 100")]
    [InlineData("llama_prompt_tokens_total 100")]
    [InlineData("some_future_prefix:prompt_tokens_total 100")]
    [InlineData("prompt_tokens_total 100")]
    public void MatchesMetricNameBySuffix(string line)
    {
        var metrics = LlamaCppMetricsParser.Parse(line);

        Assert.True(metrics.Parsed);
        Assert.Equal(100, metrics.PromptTokensTotal!.Value, precision: 6);
    }

    [Fact]
    public void LabelsAndTrailingTimestamp_AreAccepted()
    {
        // Label values may contain spaces and punctuation; a sample can carry a timestamp.
        var metrics = LlamaCppMetricsParser.Parse(
            """llamacpp:prompt_tokens_total{model="Qwen 3, 35B",slot="0"} 4321 1730000000000""");

        Assert.True(metrics.Parsed);
        Assert.Equal(4321, metrics.PromptTokensTotal!.Value, precision: 6);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("# HELP llamacpp:prompt_tokens_total nothing here")]
    [InlineData("# TYPE llamacpp:prompt_tokens_total counter")]
    [InlineData("llamacpp:kv_cache_tokens 4096")]
    [InlineData(null)]
    public void MissingMetrics_YieldNotParsed(string? body)
    {
        var metrics = LlamaCppMetricsParser.Parse(body);

        Assert.False(metrics.Parsed);
        Assert.Null(metrics.PromptTokensTotal);
        Assert.Null(metrics.TokensPredictedTotal);
        Assert.Null(metrics.RequestsProcessing);
    }

    [Theory]
    [InlineData("llamacpp:prompt_tokens_total notanumber")]
    [InlineData("llamacpp:prompt_tokens_total")]
    [InlineData("garbage")]
    [InlineData("llamacpp:prompt_tokens_total{unterminated 123")]
    [InlineData("llamacpp:prompt_tokens_total NaN")]
    [InlineData("llamacpp:prompt_tokens_total Infinity")]
    public void MalformedLines_AreIgnored(string line)
    {
        var metrics = LlamaCppMetricsParser.Parse(line);

        Assert.False(metrics.Parsed);
    }

    [Fact]
    public void MalformedLines_DoNotHideOtherMetrics()
    {
        var metrics = LlamaCppMetricsParser.Parse("""
            llamacpp:prompt_tokens_total garbage
            llamacpp:tokens_predicted_total 55
            # a comment
            llamacpp:requests_processing
            """);

        Assert.True(metrics.Parsed);
        Assert.Null(metrics.PromptTokensTotal);
        Assert.Equal(55, metrics.TokensPredictedTotal!.Value, precision: 6);
        Assert.Null(metrics.RequestsProcessing);
    }

    [Theory]
    [InlineData("llamacpp:prompt_tokens_total -1")]
    [InlineData("llamacpp:tokens_predicted_total -500")]
    [InlineData("llamacpp:requests_processing -2")]
    public void NegativeValues_AreIgnored(string line)
    {
        Assert.False(LlamaCppMetricsParser.Parse(line).Parsed);
    }

    [Fact]
    public void RequestsProcessing_IsRoundedToAnIntegerGauge()
    {
        Assert.Equal(2, LlamaCppMetricsParser.Parse("llamacpp:requests_processing 1.6").RequestsProcessing);
    }
}
