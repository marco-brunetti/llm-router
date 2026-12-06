using LR.Core.Models;

namespace LR.Providers;

/// <summary>
/// Turns the chunks of one streamed request into a token delta for the live speed tracker.
/// Providers that put a running <c>completion_tokens</c> count on each frame (vLLM with
/// continuous usage stats) are exact, including under speculative/MTP decoding where one frame
/// carries several tokens. Everything else falls back to one token per content/reasoning chunk,
/// which is approximate but matches how those engines stream.
/// </summary>
public sealed class StreamTokenCounter
{
    private int _fallbackTokens;
    private int? _lastReportedTokens;

    /// <summary>
    /// True when the chunks contain actual model output (text, reasoning, or a tool-call
    /// fragment) — the signal for the first-token phase transition.
    /// </summary>
    public static bool HasOutput(IReadOnlyList<RouteStreamChunk> chunks)
    {
        foreach (var chunk in chunks)
        {
            if (!string.IsNullOrEmpty(chunk.TextDelta)
                || !string.IsNullOrEmpty(chunk.ReasoningContentDelta)
                || chunk.ToolCallDeltas is { Count: > 0 })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Accounts one SSE frame's chunks and returns how many new tokens it represents. Call once
    /// per frame (not once per chunk): several chunks can share one frame's running usage count.
    /// </summary>
    public int AccountFrame(IReadOnlyList<RouteStreamChunk> chunks)
    {
        int? reported = null;
        foreach (var chunk in chunks)
        {
            if (chunk.CompletionTokens is int tokens && tokens >= 0)
                reported = tokens;
        }

        if (reported is int current)
        {
            // A provider may start reporting usage after several fallback-counted frames. Use the
            // fallback count as the baseline so those tokens aren't counted twice.
            int baseline = _lastReportedTokens ?? _fallbackTokens;
            if (current <= baseline)
            {
                _lastReportedTokens = Math.Max(current, baseline);
                return 0;
            }

            _lastReportedTokens = current;
            return current - baseline;
        }

        int fallback = 0;
        foreach (var chunk in chunks)
        {
            if (!string.IsNullOrEmpty(chunk.TextDelta) || !string.IsNullOrEmpty(chunk.ReasoningContentDelta))
                fallback++;
        }

        _fallbackTokens += fallback;
        // Keep the running baseline in step when reported usage appears later or resumes.
        if (_lastReportedTokens is int last)
            _lastReportedTokens = last + fallback;

        return fallback;
    }
}
