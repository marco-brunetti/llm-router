using LR.Core.Services;

namespace LR.Core.Tests.Services;

public class LlamaSlotsSnapshotTests
{
    // Shape taken from a real llama.cpp /slots response: 4 slots, one processing (id 1) with a
    // 35208-token cached prompt and 498 tokens generated so far, the rest idle. n_ctx 128000 each.
    private const string RealShape = """
        [
          {"id":0,"n_ctx":128000,"is_processing":false},
          {"id":1,"n_ctx":128000,"is_processing":true,"id_task":1362,
           "n_prompt_tokens":35208,"n_prompt_tokens_processed":2331,"n_prompt_tokens_cache":32376,
           "next_token":[{"has_next_token":true,"n_remain":63502,"n_decoded":498}]},
          {"id":2,"n_ctx":128000,"is_processing":false,"n_prompt_tokens":0,
           "next_token":[{"has_next_token":false,"n_remain":-1,"n_decoded":0}]},
          {"id":3,"n_ctx":128000,"is_processing":false,"n_prompt_tokens":0,
           "next_token":[{"has_next_token":false,"n_remain":-1,"n_decoded":0}]}
        ]
        """;

    [Fact]
    public void FromJson_AggregatesBusiestSlotAndTotals()
    {
        var usage = LlamaSlotsSnapshot.FromJson(RealShape);

        Assert.NotNull(usage);
        Assert.Equal(4, usage!.TotalSlots);
        Assert.Equal(1, usage.BusySlots);
        Assert.Equal(35208 + 498, usage.UsedTokens);
        Assert.Equal(128000 * 4, usage.ContextLimit);

        // Live prefill progress and the current request's prompt size.
        Assert.Equal(2331, usage.PromptTokensProcessed);
        Assert.Equal(35208, usage.PromptTokensTotal);

        // Busiest slot: 35706 / 128000 ≈ 0.279
        Assert.Equal(35706.0 / 128000.0, usage.BusiestSlotUsageRatio!.Value, precision: 4);
        // Aggregate is far lower — only one of four slots holds tokens.
        Assert.Equal(35706.0 / 512000.0, usage.AggregateUsageRatio!.Value, precision: 4);
    }

    [Fact]
    public void FromJson_SumsProcessedPromptTokensAcrossParallelSlots()
    {
        var usage = LlamaSlotsSnapshot.FromJson("""
            [
              {"id":0,"n_ctx":4096,"is_processing":true,"n_prompt_tokens":4096,"n_prompt_tokens_processed":1024},
              {"id":1,"n_ctx":4096,"is_processing":true,"n_prompt_tokens":2048,"n_prompt_tokens_processed":2048},
              {"id":2,"n_ctx":4096,"is_processing":false,"n_prompt_tokens_processed":0}
            ]
            """);

        Assert.NotNull(usage);
        Assert.Equal(2, usage!.BusySlots);
        Assert.Equal(1024 + 2048, usage.PromptTokensProcessed);
        Assert.Equal(4096 + 2048, usage.PromptTokensTotal);
    }

    [Fact]
    public void FromJson_PresentZeroProcessed_ReportsZero()
    {
        var usage = LlamaSlotsSnapshot.FromJson(
            """[{"id":0,"n_ctx":4096,"is_processing":true,"n_prompt_tokens":5000,"n_prompt_tokens_processed":0}]""");

        Assert.NotNull(usage);
        // Zero is a valid "prefill just started" sample; it must not be treated as missing.
        Assert.Equal(0, usage!.PromptTokensProcessed);
    }

    [Fact]
    public void FromJson_NoProcessedField_ReportsNull()
    {
        // Builds before the field existed only expose the prompt size, so the provider can fall
        // back to the Prometheus counter.
        var usage = LlamaSlotsSnapshot.FromJson(
            """[{"id":0,"n_ctx":4096,"is_processing":true,"n_prompt_tokens":1000}]""");

        Assert.NotNull(usage);
        Assert.Null(usage!.PromptTokensProcessed);
        Assert.Equal(1000, usage.PromptTokensTotal);
    }

    [Fact]
    public void FromJson_AcceptsSlotsWrapperObject()
    {
        var usage = LlamaSlotsSnapshot.FromJson("""{"slots":[{"id":0,"n_ctx":1000,"is_processing":true,"n_prompt_tokens":250}]}""");

        Assert.NotNull(usage);
        Assert.Equal(0.25, usage!.BusiestSlotUsageRatio!.Value, precision: 5);
        Assert.Equal(250, usage.UsedTokens);
    }

    [Fact]
    public void FromJson_AllSlotsIdle_ReportsZeroUsage()
    {
        var usage = LlamaSlotsSnapshot.FromJson("""[{"id":0,"n_ctx":4096,"is_processing":false}]""");

        Assert.NotNull(usage);
        Assert.Equal(0, usage!.BusiestSlotUsageRatio);
        Assert.Equal(0, usage.UsedTokens);
        Assert.Equal(0, usage.BusySlots);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"error\":\"slots endpoint disabled\"}")]
    public void FromJson_ReturnsNull_OnUnusableBody(string? body)
    {
        Assert.Null(LlamaSlotsSnapshot.FromJson(body));
    }

    [Fact]
    public void FromJson_ReadsBasaltSlotShape()
    {
        // Basalt's llama.cpp-compatible /slots: prompt_tokens + generated while a request runs,
        // prefill_done for prompt progress, and ctx_used for held context (including idle cache).
        var usage = LlamaSlotsSnapshot.FromJson("""
            [
              {"id":0,"n_ctx":162000,"is_processing":true,"state":"decoding","prompt_tokens":1566,
               "prefill_done":1566,"generated":300,"ctx_used":1866},
              {"id":1,"n_ctx":162000,"is_processing":false,"state":"idle","prompt_tokens":0,
               "prefill_done":0,"generated":0,"ctx_used":500}
            ]
            """);

        Assert.NotNull(usage);
        Assert.Equal(2, usage!.TotalSlots);
        Assert.Equal(1, usage.BusySlots);
        Assert.Equal(1566 + 300 + 500, usage.UsedTokens);
        Assert.Equal(162000 * 2, usage.ContextLimit);
        Assert.Equal(1566, usage.PromptTokensProcessed);
        Assert.Equal(1566, usage.PromptTokensTotal);
        Assert.Equal(1866.0 / 162000.0, usage.BusiestSlotUsageRatio!.Value, precision: 6);
    }

    [Fact]
    public void FromJson_BasaltPrefillProgress_IsReported()
    {
        var usage = LlamaSlotsSnapshot.FromJson("""
            [{"id":0,"n_ctx":162000,"is_processing":true,"state":"prefill","prompt_tokens":9000,
              "prefill_done":1234,"generated":0,"ctx_used":1234}]
            """);

        Assert.NotNull(usage);
        Assert.Equal(1234, usage!.PromptTokensProcessed);
        Assert.Equal(9000, usage.PromptTokensTotal);
        Assert.Equal(1234, usage.UsedTokens);
    }
}
