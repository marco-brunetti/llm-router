namespace LR.Core.Models;

/// <summary>
/// State of a server's live throughput tracking. <see cref="Idle"/> means no request is in
/// flight (or the active state went stale); the last completed values are still shown.
/// </summary>
public enum LiveSpeedPhase
{
    Idle,
    Prefilling,
    Generating,
}

/// <summary>
/// Point-in-time view of one server's throughput: the live prompt-processing rate when the engine
/// reports one, the live generation rate while a request is generating, and the last completed
/// request's prefill/generation rates. Prompt-processing (prefill) speed from the generic tracker
/// is not known until a request finishes or produces its first token, so the live PP field stays
/// null for engines that do not publish their own live rate — it is never fabricated.
/// </summary>
/// <param name="ServerId">The server instance this snapshot belongs to.</param>
/// <param name="PresetId">The active preset, when known. Last values belong to this preset.</param>
/// <param name="Phase">Current live phase.</param>
/// <param name="PromptTokensPerSecond">Engine-reported live prefill rate; null when unknown or idle.</param>
/// <param name="GenerationTokensPerSecond">Live generation rate over the sliding window; null when idle.</param>
/// <param name="LastPromptTokensPerSecond">Prefill rate of the last completed request.</param>
/// <param name="LastGenerationTokensPerSecond">Generation rate of the last completed request.</param>
/// <param name="PhaseStartedAt">When the current non-idle phase began; null when idle.</param>
/// <param name="LastCompletedAt">When the last request completed or failed.</param>
/// <param name="ActiveRequests">Number of in-flight requests; 0 when idle or stale.</param>
public sealed record LiveSpeedSnapshot(
    Guid ServerId,
    Guid? PresetId,
    LiveSpeedPhase Phase,
    double? PromptTokensPerSecond,
    double? GenerationTokensPerSecond,
    double? LastPromptTokensPerSecond,
    double? LastGenerationTokensPerSecond,
    DateTimeOffset? PhaseStartedAt,
    DateTimeOffset? LastCompletedAt,
    int ActiveRequests);
