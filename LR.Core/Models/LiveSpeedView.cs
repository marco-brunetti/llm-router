namespace LR.Core.Models;

/// <summary>
/// Display projection of a <see cref="LiveSpeedSnapshot"/> shared by the dashboard page and the
/// per-second server-load broadcast. It enforces two rules in one place:
/// <list type="bullet">
/// <item>Live prompt-processing speed is never fabricated: it is only present when the engine
/// reported one for the in-flight request (e.g. PolyStrata); otherwise <see cref="PpTps"/> stays
/// null and only the last completed PP is available.</item>
/// <item>Live and last values are only exposed when the snapshot belongs to the server's active
/// preset, so switching models cannot show the previous model's numbers.</item>
/// </list>
/// </summary>
/// <param name="PresetId">Preset the snapshot belongs to, when known.</param>
/// <param name="Phase">Current live phase.</param>
/// <param name="PpTps">Engine-reported live prefill rate; null when the engine does not report one or the server is idle.</param>
/// <param name="GenTps">Live generation rate; null when not generating.</param>
/// <param name="PrefillElapsedMs">Elapsed time in the current prefill phase, computed from <see cref="LiveSpeedSnapshot.PhaseStartedAt"/>.</param>
/// <param name="LastPpTps">Prefill rate of the last completed request for the active preset.</param>
/// <param name="LastGenTps">Generation rate of the last completed request for the active preset.</param>
/// <param name="LastCompletedAt">When the last request for the active preset completed.</param>
public sealed record LiveSpeedView(
    Guid? PresetId,
    LiveSpeedPhase Phase,
    double? PpTps,
    double? GenTps,
    int? PrefillElapsedMs,
    double? LastPpTps,
    double? LastGenTps,
    DateTimeOffset? LastCompletedAt)
{
    /// <summary>A view with no phase and no values (idle / not available).</summary>
    public static LiveSpeedView Empty { get; } =
        new(null, LiveSpeedPhase.Idle, null, null, null, null, null, null);

    /// <summary>
    /// Projects a snapshot for display. Returns <see cref="Empty"/> when the server is not running,
    /// the tracker has no state for it, or the state belongs to a different preset than the one the
    /// server currently serves.
    /// </summary>
    public static LiveSpeedView From(
        LiveSpeedSnapshot? snapshot,
        Guid? activePresetId,
        DateTimeOffset now,
        bool isRunning = true)
    {
        if (!isRunning || snapshot is null)
            return Empty;

        // A snapshot left over from another preset must not leak that model's live or last
        // numbers onto the card. Starting an engine resets the tracker; this is belt and braces.
        if (activePresetId is Guid active
            && snapshot.PresetId is Guid tracked
            && tracked != active)
        {
            return Empty;
        }

        // PhaseStartedAt marks the start of the current non-idle phase, so this is a true prefill
        // elapsed only while the request is still prefilling.
        int? prefillElapsedMs = snapshot.Phase == LiveSpeedPhase.Prefilling
            && snapshot.PhaseStartedAt is { } startedAt
                ? (int)Math.Max(0, (now - startedAt).TotalMilliseconds)
                : null;

        return new LiveSpeedView(
            snapshot.PresetId,
            snapshot.Phase,
            snapshot.Phase == LiveSpeedPhase.Idle ? null : snapshot.PromptTokensPerSecond,
            snapshot.GenerationTokensPerSecond,
            prefillElapsedMs,
            snapshot.LastPromptTokensPerSecond,
            snapshot.LastGenerationTokensPerSecond,
            snapshot.LastCompletedAt);
    }
}
