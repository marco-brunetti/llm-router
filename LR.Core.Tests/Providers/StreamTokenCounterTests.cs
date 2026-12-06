using LR.Core.Models;
using LR.Providers;

namespace LR.Core.Tests.Providers;

/// <summary>
/// Guards the streamed-chunk token accounting used by <c>ManagedServerProviderBase</c> to feed the
/// live speed tracker. Kept as a standalone helper so it can be tested without an HTTP stream.
/// </summary>
public class StreamTokenCounterTests
{
    private static RouteStreamChunk TextChunk(string text, int? completionTokens = null) =>
        new() { TextDelta = text, CompletionTokens = completionTokens };

    private static RouteStreamChunk ReasoningChunk(string text, int? completionTokens = null) =>
        new() { TextDelta = string.Empty, ReasoningContentDelta = text, CompletionTokens = completionTokens };

    [Fact]
    public void HasOutput_DetectsTextReasoningAndToolDeltas()
    {
        Assert.True(StreamTokenCounter.HasOutput([TextChunk("x")]));
        Assert.True(StreamTokenCounter.HasOutput([ReasoningChunk("x")]));
        Assert.True(StreamTokenCounter.HasOutput([new RouteStreamChunk
        {
            ToolCallDeltas = [new LR.Core.Models.OpenAI.ChatToolCall()],
        }]));

        Assert.False(StreamTokenCounter.HasOutput([]));
        Assert.False(StreamTokenCounter.HasOutput([new RouteStreamChunk()]));
    }

    [Fact]
    public void WithoutUsage_CountsOneTokenPerContentOrReasoningChunk()
    {
        var counter = new StreamTokenCounter();

        Assert.Equal(2, counter.AccountFrame([TextChunk("a"), ReasoningChunk("b")]));
        Assert.Equal(1, counter.AccountFrame([TextChunk("c")]));
        Assert.Equal(0, counter.AccountFrame([new RouteStreamChunk
        {
            ToolCallDeltas = [new LR.Core.Models.OpenAI.ChatToolCall()],
        }]));
    }

    [Fact]
    public void RunningCompletionTokens_UsesTheDelta()
    {
        var counter = new StreamTokenCounter();

        Assert.Equal(1, counter.AccountFrame([TextChunk("a", completionTokens: 1)]));
        Assert.Equal(2, counter.AccountFrame([TextChunk("b", completionTokens: 3)]));
        Assert.Equal(0, counter.AccountFrame([TextChunk("c", completionTokens: 3)]));
        Assert.Equal(4, counter.AccountFrame([TextChunk("d", completionTokens: 7)]));
    }

    [Fact]
    public void MultipleChunksInOneFrame_ShareOneRunningCount()
    {
        var counter = new StreamTokenCounter();

        // Speculative decoding can put several tokens in one frame; the frame's usage count is a
        // running total, so the two chunks must not each add it.
        Assert.Equal(5, counter.AccountFrame([TextChunk("a", 5), TextChunk("b", 5)]));
        Assert.Equal(2, counter.AccountFrame([TextChunk("c", 7)]));
    }

    [Fact]
    public void FallbackTokensBeforeUsage_AreNotDoubleCounted()
    {
        var counter = new StreamTokenCounter();

        // Two frames without usage are counted heuristically.
        Assert.Equal(2, counter.AccountFrame([TextChunk("a"), TextChunk("b")]));

        // Usage appears and already includes those two tokens — no new delta.
        Assert.Equal(0, counter.AccountFrame([TextChunk("c", completionTokens: 2)]));

        // Subsequent usage keeps advancing from that baseline.
        Assert.Equal(3, counter.AccountFrame([TextChunk("d", completionTokens: 5)]));
    }
}
