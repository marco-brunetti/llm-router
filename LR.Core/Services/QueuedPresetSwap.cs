using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// Decides whether an idle, running server should be swapped to a different preset because a
/// request is waiting in the queue for another model hosted by that same server.
///
/// Normally a queued request matches the server's active preset, and the dispatcher drains it
/// directly. But a request can arrive for preset B while the server is still starting preset A
/// (or while it is busy serving A): routing queues B without swapping, and once A is ready the
/// queue has no matching waiter for A. Without this check B would stay queued until
/// <see cref="GatewaySettings.QueueTimeoutSeconds"/> expires. The caller must only invoke this
/// when the server has no in-flight requests, so a swap cannot disrupt active work.
/// </summary>
public static class QueuedPresetSwap
{
    /// <summary>
    /// Returns the preset id to swap <paramref name="server"/> to, or null when no swap is
    /// needed or allowed. Presets on other servers, unavailable presets and Batch presets are
    /// never chosen; a waiter for the currently active preset suppresses the swap.
    /// </summary>
    public static Guid? FindPresetForServer(
        ServerInstance server,
        EngineModality modality,
        IReadOnlyList<RouteRequest> pending,
        Func<Guid, ModelPreset?> getPreset)
    {
        if (server.ActivePresetId is not Guid activePreset)
            return null;

        var waiters = pending.Where(r => r.Modality == modality).ToList();
        if (waiters.Count == 0)
            return null;

        // Keep the active preset loaded while it still has queued work of its own.
        if (waiters.Any(r => MatchesPreset(r, activePreset)))
            return null;

        foreach (var request in waiters)
        {
            var candidateIds = request.CandidatePresetIds.Count > 0
                ? request.CandidatePresetIds
                : request.PresetId is Guid presetId ? [presetId] : [];

            foreach (var candidateId in candidateIds)
            {
                if (candidateId == activePreset)
                    continue;

                var preset = getPreset(candidateId);
                if (preset is null
                    || preset.Id == activePreset
                    || preset.ServerInstanceId != server.Id
                    || !preset.IsModelAvailable
                    || preset.AdmissionClass == ModelAdmissionClass.Batch)
                    continue;

                return preset.Id;
            }
        }

        return null;
    }

    private static bool MatchesPreset(RouteRequest request, Guid presetId) =>
        request.CandidatePresetIds.Count > 0
            ? request.CandidatePresetIds.Contains(presetId)
            : request.PresetId is null || request.PresetId == presetId;
}
