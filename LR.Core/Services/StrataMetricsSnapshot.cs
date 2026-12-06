using System.Text.Json;

namespace LR.Core.Services;

/// <summary>
/// Reads PolyStrata's own <c>/metrics</c> payload. Unlike llama.cpp's Prometheus text format,
/// Strata returns a JSON document with a <c>live</c> object describing the current request:
/// <code>
/// "live": { "state": "generating", "phase": "thinking",
///           "prefill_tok_s_mean": 342.3, ... }
/// </code>
/// Only the current request's prefill rate is needed here; the bulky <c>history</c> arrays are
/// never materialised beyond the parsed document. Kept separate from the provider so the parsing
/// is unit-testable without an HTTP round trip.
/// </summary>
public static class StrataMetricsSnapshot
{
    /// <summary>
    /// Parses <c>live.prefill_tok_s_mean</c>. Returns null when the body is empty, not JSON, has
    /// no <c>live</c> object, or the field is missing/null/non-numeric. A non-positive value also
    /// yields null (the request has no measured prefill rate yet).
    /// </summary>
    public static double? PrefillTokensPerSecondFromJson(string? body) =>
        TryParsePrefillTokensPerSecond(body, out var value) ? value : null;

    /// <summary>
    /// Parses <c>live.prefill_tok_s_mean</c>, telling "not a usable metrics payload" apart from
    /// "the field is absent/null". Returns false for empty or malformed JSON, or when there is no
    /// <c>live</c> object; <paramref name="tokensPerSecond"/> is then null. When the <c>live</c>
    /// object exists but the field is missing/null, returns true with a null value so a caller can
    /// clear a stale rate without discarding the rest of the snapshot.
    /// </summary>
    public static bool TryParsePrefillTokensPerSecond(string? body, out double? tokensPerSecond)
    {
        tokensPerSecond = null;
        if (string.IsNullOrWhiteSpace(body))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(body);
            return TryReadPrefill(doc.RootElement, out tokensPerSecond);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadPrefill(JsonElement root, out double? tokensPerSecond)
    {
        tokensPerSecond = null;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("live", out var live)
            || live.ValueKind != JsonValueKind.Object)
            return false;

        if (live.TryGetProperty("prefill_tok_s_mean", out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out var rate)
            && rate > 0)
        {
            tokensPerSecond = rate;
        }

        return true;
    }
}
