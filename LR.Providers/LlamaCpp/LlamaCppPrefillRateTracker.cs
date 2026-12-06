namespace LR.Providers.LlamaCpp;

/// <summary>
/// Converts successive samples of llama.cpp's prompt-processing progress into a current
/// prompt-processing rate (tokens/s) for the dashboard. Two sources use it:
/// <c>/slots</c>'s <c>n_prompt_tokens_processed</c> (primary: per-request progress that resets
/// when a new request starts) and the Prometheus <c>prompt_tokens_total</c> counter (fallback for
/// builds without that field: cumulative since server start).
///
/// The first sample only establishes a baseline. While the value advances, each call returns
/// <c>delta tokens / delta seconds</c>. While it is unchanged (the request has moved on to
/// generation) the call returns null but <see cref="LastRate"/> keeps the request's last measured
/// rate, so the caller can retain it instead of clearing it. A decreasing value is treated as a
/// reset: the new value becomes the baseline and no (negative) rate is reported. For the
/// per-request slot progress such a decrease is a new request rather than a server restart, so
/// callers can pass <c>retainRateOnDecrease: true</c> to keep the previous rate visible until the
/// new prefill produces its first advancing sample. A gap longer than
/// <see cref="MaxSampleInterval"/> is also treated as a fresh baseline, so time spent idle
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
    /// Records one <c>/slots</c> sample of the current request's prefill progress. An idle
    /// snapshot (no busy slot) resets the baseline and rate so the idle gap is never folded into
    /// the next prefill. While busy, the processed count is fed through <see cref="Observe"/> with
    /// the previous rate retained across a per-request decrease (a new request resetting its
    /// progress). Returns the newly measured rate, or null when the caller should keep
    /// <see cref="LastRate"/>.
    /// </summary>
    public double? ObserveSlotProgress(int promptTokensProcessed, bool busy, DateTimeOffset scrapeAt)
    {
        if (!busy)
        {
            Reset();
            return null;
        }

        return Observe(promptTokensProcessed, scrapeAt, retainRateOnDecrease: true);
    }

    /// <summary>
    /// Records one scrape. Returns a positive rate when the prompt-token value advanced since the
    /// previous sample; otherwise null (first sample, unchanged value, reset, stale gap, or a
    /// non-positive elapsed time). A decrease rebaselines; with
    /// <paramref name="retainRateOnDecrease"/> the previous rate is kept (per-request slot
    /// progress), otherwise it is dropped (a cumulative counter reset means a server restart).
    /// </summary>
    public double? Observe(double promptTokensTotal, DateTimeOffset scrapeAt, bool retainRateOnDecrease = false)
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
                // Reset: keep the new value as the baseline and report nothing. For per-request
                // slot progress the caller may want the previous request's rate retained while
                // the next prefill warms up.
                if (!retainRateOnDecrease)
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
