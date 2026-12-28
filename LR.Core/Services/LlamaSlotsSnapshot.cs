using System.Text.Json;

using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// Turns a llama.cpp <c>/slots</c> response into a <see cref="LlamaRuntimeUsage"/> snapshot.
/// Kept separate from the provider so the aggregation is unit-testable without an HTTP round trip.
/// </summary>
public static class LlamaSlotsSnapshot
{
    /// <summary>
    /// Parses a <c>/slots</c> response body. Accepts both a bare JSON array and the
    /// <c>{ "slots": [...] }</c> wrapper some builds use. Returns null when the body isn't a
    /// recognisable slots payload.
    /// </summary>
    public static LlamaRuntimeUsage? FromJson(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            return FromElement(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Aggregates the slots element. Per slot, the tokens held is <c>n_prompt_tokens</c> (the
    /// cached prompt) plus <c>n_decoded</c> from the first <c>next_token</c> entry (tokens
    /// generated so far this turn); slots that have never run report zero. The live prefill
    /// progress is the sum of <c>n_prompt_tokens_processed</c> across slots; it is only reported
    /// when at least one slot carries the field so older builds can fall back to <c>/metrics</c>.
    /// </summary>
    public static LlamaRuntimeUsage? FromElement(JsonElement root)
    {
        JsonElement slots;
        if (root.ValueKind == JsonValueKind.Array)
            slots = root;
        else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("slots", out var s) && s.ValueKind == JsonValueKind.Array)
            slots = s;
        else
            return null;

        int totalSlots = 0, busySlots = 0;
        long usedSum = 0, ctxSum = 0;
        long promptProcessedSum = 0, promptTotalSum = 0;
        bool sawProcessed = false, sawPromptTotal = false;
        double busiestRatio = 0;

        foreach (var slot in slots.EnumerateArray())
        {
            totalSlots++;

            int nCtx = slot.TryGetProperty("n_ctx", out var c) && c.TryGetInt32(out var cv) ? cv : 0;
            if (slot.TryGetProperty("is_processing", out var p) && p.ValueKind == JsonValueKind.True)
                busySlots++;

            // n_prompt_tokens is present even at zero (a fresh request), so record that the field
            // was seen rather than treating 0 as missing. Basalt's llama.cpp-compatible /slots
            // calls the same field prompt_tokens.
            int promptTokens = 0;
            if (slot.TryGetProperty("n_prompt_tokens", out var pt) && pt.TryGetInt32(out var ptv) && ptv >= 0)
            {
                promptTokens = ptv;
                sawPromptTotal = true;
                promptTotalSum += ptv;
            }
            else if (slot.TryGetProperty("prompt_tokens", out var bpt) && bpt.TryGetInt32(out var bptv) && bptv >= 0)
            {
                promptTokens = bptv;
                sawPromptTotal = true;
                promptTotalSum += bptv;
            }

            // Progress of the current request's prefill. Read even at zero: that is a valid
            // "just started" sample and must not fall through to the Prometheus fallback.
            // Basalt names the field prefill_done.
            if (slot.TryGetProperty("n_prompt_tokens_processed", out var npp) && npp.TryGetInt32(out var nppv) && nppv >= 0)
            {
                sawProcessed = true;
                promptProcessedSum += nppv;
            }
            else if (slot.TryGetProperty("prefill_done", out var bpd) && bpd.TryGetInt32(out var bpdv) && bpdv >= 0)
            {
                sawProcessed = true;
                promptProcessedSum += bpdv;
            }

            int decoded = 0;
            if (slot.TryGetProperty("next_token", out var nt) && nt.ValueKind == JsonValueKind.Array && nt.GetArrayLength() > 0
                && nt[0].TryGetProperty("n_decoded", out var nd) && nd.TryGetInt32(out var ndv) && ndv > 0)
                decoded = ndv;
            else if (slot.TryGetProperty("generated", out var bgen) && bgen.TryGetInt32(out var bgenv) && bgenv > 0)
                decoded = bgenv;

            // Basalt also reports the slot's held context directly (including a cached
            // conversation while idle); prefer that figure when present.
            int used = slot.TryGetProperty("ctx_used", out var cu) && cu.TryGetInt32(out var cuv) && cuv >= 0
                ? cuv
                : promptTokens + decoded;
            usedSum += used;
            ctxSum += nCtx;

            if (nCtx > 0)
                busiestRatio = Math.Max(busiestRatio, (double)used / nCtx);
        }

        return new LlamaRuntimeUsage
        {
            BusiestSlotUsageRatio = ctxSum > 0 ? busiestRatio : null,
            AggregateUsageRatio = ctxSum > 0 ? (double)usedSum / ctxSum : null,
            UsedTokens = (int)Math.Min(usedSum, int.MaxValue),
            ContextLimit = (int)Math.Min(ctxSum, int.MaxValue),
            BusySlots = busySlots,
            TotalSlots = totalSlots,
            PromptTokensProcessed = sawProcessed ? (int)Math.Min(promptProcessedSum, int.MaxValue) : null,
            PromptTokensTotal = sawPromptTotal ? (int)Math.Min(promptTotalSum, int.MaxValue) : null,
            CapturedAt = DateTimeOffset.UtcNow,
        };
    }
}
