using System.Globalization;

namespace LR.Providers.LlamaCpp;

/// <summary>
/// The llama.cpp Prometheus counters used to derive a live prompt-processing rate.
/// </summary>
public sealed record LlamaCppMetrics
{
    /// <summary><c>prompt_tokens_total</c>: cumulative prompt tokens processed since start.</summary>
    public double? PromptTokensTotal { get; init; }

    /// <summary><c>tokens_predicted_total</c>: cumulative generated tokens since start.</summary>
    public double? TokensPredictedTotal { get; init; }

    /// <summary><c>requests_processing</c>: requests currently being processed.</summary>
    public int? RequestsProcessing { get; init; }

    /// <summary>True when at least one recognised metric was read from the payload.</summary>
    public bool Parsed { get; init; }
}

/// <summary>
/// Parses llama.cpp's Prometheus text <c>/metrics</c> endpoint (enabled with <c>--metrics</c>).
/// Only the counters needed for the dashboard's live throughput are extracted; everything else
/// is skipped. Metric names are matched by suffix so builds that prefix them differently
/// (<c>llamacpp:prompt_tokens_total</c>, <c>llama_prompt_tokens_total</c>, a future
/// <c>x:prompt_tokens_total</c>, …) keep working.
///
/// Comments (<c># HELP</c>/<c># TYPE</c>), blank lines, label sets, optional trailing timestamps
/// and any line with a malformed or negative value are ignored rather than throwing.
/// </summary>
public static class LlamaCppMetricsParser
{
    private const string PromptTokensSuffix = "prompt_tokens_total";
    private const string PredictedTokensSuffix = "tokens_predicted_total";
    private const string RequestsProcessingSuffix = "requests_processing";

    /// <summary>
    /// Parses a <c>/metrics</c> body. Never throws: an empty, truncated or garbage payload returns
    /// a result with <see cref="LlamaCppMetrics.Parsed"/> false.
    /// </summary>
    public static LlamaCppMetrics Parse(string? body)
    {
        double? promptTokens = null;
        double? predictedTokens = null;
        int? requestsProcessing = null;

        if (!string.IsNullOrEmpty(body))
        {
            foreach (var line in body.Split('\n'))
            {
                if (!TryReadSample(line, out var name, out var value) || !IsUsableCounter(value))
                    continue;

                if (name.EndsWith(PromptTokensSuffix, StringComparison.Ordinal))
                {
                    promptTokens = value;
                }
                else if (name.EndsWith(PredictedTokensSuffix, StringComparison.Ordinal))
                {
                    predictedTokens = value;
                }
                else if (name.EndsWith(RequestsProcessingSuffix, StringComparison.Ordinal) && value <= int.MaxValue)
                {
                    requestsProcessing = (int)Math.Round(value, MidpointRounding.AwayFromZero);
                }
            }
        }

        return new LlamaCppMetrics
        {
            PromptTokensTotal = promptTokens,
            TokensPredictedTotal = predictedTokens,
            RequestsProcessing = requestsProcessing,
            Parsed = promptTokens.HasValue || predictedTokens.HasValue || requestsProcessing.HasValue,
        };
    }

    /// <summary>Counters are cumulative and never negative; NaN/∞ and garbage are not usable.</summary>
    private static bool IsUsableCounter(double value) => double.IsFinite(value) && value >= 0;

    /// <summary>
    /// Reads one Prometheus sample line: the metric name (without its <c>{…}</c> label set) and the
    /// first value field. Returns false for comments, blanks and lines with no usable sample.
    /// </summary>
    private static bool TryReadSample(string line, out string name, out double value)
    {
        name = string.Empty;
        value = 0;

        int i = 0;
        while (i < line.Length && char.IsWhiteSpace(line[i]))
            i++;
        if (i >= line.Length || line[i] == '#')
            return false;

        int nameStart = i;
        while (i < line.Length && !char.IsWhiteSpace(line[i]) && line[i] != '{')
            i++;
        name = line[nameStart..i];
        if (name.Length == 0)
            return false;

        // Skip the label set, respecting quoted values that may themselves contain '}' or spaces.
        if (i < line.Length && line[i] == '{')
        {
            i++;
            bool inQuotes = false;
            while (i < line.Length)
            {
                char c = line[i];
                if (c == '\\' && inQuotes)
                {
                    i += 2;
                    continue;
                }

                if (c == '"')
                {
                    inQuotes = !inQuotes;
                }
                else if (c == '}' && !inQuotes)
                {
                    i++;
                    break;
                }

                i++;
            }
        }

        while (i < line.Length && char.IsWhiteSpace(line[i]))
            i++;
        int valueStart = i;
        while (i < line.Length && !char.IsWhiteSpace(line[i]))
            i++;
        if (valueStart == i)
            return false;

        return double.TryParse(line[valueStart..i], NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
