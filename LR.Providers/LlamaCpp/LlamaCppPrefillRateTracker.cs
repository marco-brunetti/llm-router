namespace LR.Providers.LlamaCpp;

/// <summary>
/// Converts successive samples of llama.cpp's cumulative <c>prompt_tokens_total</c> counter into
/// a current prompt-processing rate (tokens/s) for the dashboard.
///
/// The first sample only establishes a baseline. While the counter advances, each call returns
/// <c>delta tokens / delta seconds</c>. While it is unchanged (the request has moved on to
/// generation) the call returns null but <see cref="LastRate"/> keeps the request's last measured
/// rate, so the caller can retain it instead of clearing it. A decreasing counter is treated as a
/// reset: the new value becomes the baseline and no (negative) rate is reported. A gap longer
/// than <see cref="MaxSampleInterval"/> is also treated as a fresh baseline, so time spent idle
/// between requests is never folded into the first prefill measurement.
///
/// Instances are thread-safe; the provider may refresh from a background broadcast tick.
/// </summary>
public sealed class LlamaCppPrefillRateTracker
{
    /// <summary>
    /// A gap longer than this between two scrapes means the samples no longer describe one
    /// continuous prefill (idle period, stalled tick or failed scrape), so it is rebaselined.
    /// The broadcast scrapes once a second, and the metrics request is bounded by 2 s.
    /// </summary>
    public static readonly TimeSpan MaxSampleInterval = TimeSpan.FromSeconds(10);

    private readonly object _gate = new();
    private double? _lastPromptTokens;
    private DateTimeOffset? _lastScrapeAt;
    private double? _lastRate;

    /// <summary>The most recent positive rate, retained while the prompt counter is unchanged.</summary>
    public double? LastRate
    {
        get
        {
            lock (_gate)
                return _lastRate;
        }
    }

    /// <summary>Forgets the baseline and any retained rate (server start/stop/restart, idle).</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _lastPromptTokens = null;
            _lastScrapeAt = null;
            _lastRate = null;
        }
    }

    /// <summary>
    /// Records one scrape. Returns a positive rate when the prompt-token counter advanced since the
    /// previous sample; otherwise null (first sample, unchanged counter, reset, stale gap, or a
    /// non-positive elapsed time).
    /// </summary>
    public double? Observe(double promptTokensTotal, DateTimeOffset scrapeAt)
    {
        lock (_gate)
        {
            double? previousTokens = _lastPromptTokens;
            DateTimeOffset? previousAt = _lastScrapeAt;

            _lastPromptTokens = promptTokensTotal;
            _lastScrapeAt = scrapeAt;

            if (previousTokens is not double tokens || previousAt is not DateTimeOffset at)
                return null;

            TimeSpan elapsed = scrapeAt - at;
            if (elapsed <= TimeSpan.Zero || elapsed > MaxSampleInterval)
            {
                // A new prefill (or a broken sample window): rebaseline and drop the old request's
                // rate rather than reporting a misleading value.
                _lastRate = null;
                return null;
            }

            double deltaTokens = promptTokensTotal - tokens;
            if (deltaTokens < 0)
            {
                // Counter reset: keep the new value as the baseline and report nothing.
                _lastRate = null;
                return null;
            }

            if (deltaTokens == 0)
                return null;

            double rate = deltaTokens / elapsed.TotalSeconds;
            if (!double.IsFinite(rate) || rate <= 0)
                return null;

            _lastRate = rate;
            return rate;
        }
    }
}
