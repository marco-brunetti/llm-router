using LR.Core.Services;

namespace LR.Core.Tests.Services;

/// <summary>
/// Guards the parser for PolyStrata's JSON <c>/metrics</c> payload: the dashboard shows the
/// current request's <c>live.prefill_tok_s_mean</c>, so a missing, null or malformed value must
/// never be turned into a fabricated rate.
/// </summary>
public class StrataMetricsSnapshotTests
{
    private const string SampleMetrics = """
        {
          "live": {
            "state": "generating",
            "phase": "thinking",
            "prompt_tokens": 48007,
            "generated": 498,
            "tok_s": 19.5,
            "tok_s_mean": 18.9,
            "prefill_tok_s_mean": 342.3
          },
          "history": [
            { "prompt_tokens": 1234, "prefill_tok_s_mean": 999.9 },
            { "prompt_tokens": 5678, "prefill_tok_s_mean": 888.8 }
          ]
        }
        """;

    private const string PrefillingMetrics = """
        {
          "live": {
            "state": "prefilling",
            "phase": "thinking",
            "prompt_tokens": 12000,
            "prefill_tok_s_mean": 0.0
          }
        }
        """;

    [Fact]
    public void SamplePayload_YieldsLivePrefillRate_NotHistory()
    {
        Assert.True(StrataMetricsSnapshot.TryParsePrefillTokensPerSecond(SampleMetrics, out var rate));
        Assert.Equal(342.3, rate!.Value, precision: 3);
    }

    [Fact]
    public void PrefillingZeroRate_YieldsNull()
    {
        // A request that has not measured a rate yet reports 0.0 rather than an absent field.
        Assert.True(StrataMetricsSnapshot.TryParsePrefillTokensPerSecond(PrefillingMetrics, out var rate));
        Assert.Null(rate);
    }

    [Theory]
    [InlineData("""{ "live": { "state": "generating" } }""")]                 // field missing
    [InlineData("""{ "live": { "prefill_tok_s_mean": null } }""")]             // explicit null
    [InlineData("""{ "live": { "prefill_tok_s_mean": "342.3" } }""")]          // wrong type
    [InlineData("""{ "live": null }""")]                                      // no live object
    [InlineData("""{ "state": "generating" }""")]                             // no live object
    [InlineData("""not json""")]                                              // malformed
    [InlineData("""{ "live": }""")]                                           // malformed
    [InlineData("")]                                                          // empty
    [InlineData("   ")]                                                       // whitespace
    [InlineData(null)]                                                        // null body
    public void MissingNullOrMalformed_YieldsNull(string? body)
    {
        StrataMetricsSnapshot.TryParsePrefillTokensPerSecond(body, out var rate);
        Assert.Null(rate);
    }

    [Fact]
    public void TryParse_ReportsMalformedSeparatelyFromMissingField()
    {
        Assert.False(StrataMetricsSnapshot.TryParsePrefillTokensPerSecond("not json", out _));

        // A valid metrics document whose field is absent still tells the caller to clear the
        // stale rate, without discarding the rest of the snapshot.
        Assert.True(StrataMetricsSnapshot.TryParsePrefillTokensPerSecond("""{ "live": { "state": "idle" } }""", out var missing));
        Assert.Null(missing);

        Assert.True(StrataMetricsSnapshot.TryParsePrefillTokensPerSecond(SampleMetrics, out var rate));
        Assert.Equal(342.3, rate!.Value, precision: 3);
    }
}
