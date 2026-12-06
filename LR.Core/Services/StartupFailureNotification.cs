using Microsoft.EntityFrameworkCore;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// After a cold start fails, requests that were queued for that preset would otherwise wait for
/// the queue timeout: the queue only wakes on <see cref="IRequestQueueService.ServerAvailable"/>.
/// These helpers find the same-model replicas that are still loaded and fail the rest fast, so the
/// gateway answers 503 instead of leaving the client hanging.
///
/// Everything here is best effort — a notification failure must never break startup error
/// handling.
/// </summary>
public static class StartupFailureNotification
{
    /// <summary>
    /// Presets with the same name as <paramref name="failedPresetId"/> whose server is currently
    /// running that preset healthy. The failed preset and servers still starting/errored are
    /// excluded. Empty when no other replica can serve the model.
    /// </summary>
    public static async Task<IReadOnlyCollection<Guid>> FindUsableAlternativesAsync(
        LRDbContext context,
        Guid failedPresetId,
        CancellationToken cancellationToken = default)
    {
        var failed = await context.ModelPresets.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == failedPresetId, cancellationToken);
        if (failed is null)
            return [];

        var replicas = await context.ModelPresets.AsNoTracking()
            .Where(p => p.Id != failedPresetId && p.Name == failed.Name)
            .Select(p => new { p.Id, p.ServerInstanceId })
            .ToListAsync(cancellationToken);
        if (replicas.Count == 0)
            return [];

        var serverIds = replicas.Select(r => r.ServerInstanceId).Distinct().ToList();
        var running = await context.ServerInstances.AsNoTracking()
            .Where(s => serverIds.Contains(s.Id) && s.Status == ServerStatus.Running && s.IsHealthy)
            .Select(s => new { s.Id, s.ActivePresetId })
            .ToListAsync(cancellationToken);

        return replicas
            .Where(r => running.Any(s => s.Id == r.ServerInstanceId && s.ActivePresetId == r.Id))
            .Select(r => r.Id)
            .ToList();
    }

    /// <summary>
    /// Fail queued requests that target any of <paramref name="failedPresetIds"/> (best effort).
    /// </summary>
    public static void FailPending(
        IRequestQueueService queue,
        IReadOnlyCollection<Guid> failedPresetIds,
        string reason,
        IReadOnlyCollection<Guid>? usableAlternativePresetIds)
    {
        try
        {
            if (failedPresetIds.Count > 0)
                queue.FailPendingForPresets(failedPresetIds, reason, usableAlternativePresetIds);
        }
        catch
        {
            // A broker/queue hiccup must not mask the original startup failure.
        }
    }
}
