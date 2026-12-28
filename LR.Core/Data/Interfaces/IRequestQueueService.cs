using LR.Core.Models;

namespace LR.Core.Interfaces;

/// <summary>
/// Queues incoming inference requests when all servers are busy. The service only reserves a
/// server slot; the protocol handler sends the request and owns the response/stream.
/// </summary>
public interface IRequestQueueService
{
    /// <summary>
    /// Wait until a matching server has a free slot, then return its lease. The caller must
    /// dispose the lease when the request finishes. Throws <see cref="QueueFullException"/> or
    /// <see cref="QueueTimeoutException"/>.
    /// </summary>
    Task<QueueLease> EnqueueAsync(RouteRequest request, CancellationToken cancellationToken);

    /// <summary>Signal that a server has become available so queued requests can be dispatched.</summary>
    void ServerAvailable(Guid serverId);

    /// <summary>
    /// Fail every pending request that targets <paramref name="presetId"/> (its <see cref="RouteRequest.PresetId"/>
    /// or its replica pool) with <see cref="ModelUnavailableException"/>, so the client gets a 503
    /// instead of waiting for the queue timeout when a cold start crashes. Requests whose replica
    /// pool also contains one of <paramref name="usableAlternativePresetIds"/> stay queued for the
    /// replica that can still serve them.
    /// </summary>
    void FailPendingForPreset(Guid presetId, string reason, IReadOnlyCollection<Guid>? usableAlternativePresetIds = null);

    /// <summary>
    /// Same as <see cref="FailPendingForPreset"/>, for a set of presets (e.g. every preset hosted on
    /// a server whose start failed before a specific preset could be resolved).
    /// </summary>
    void FailPendingForPresets(IReadOnlyCollection<Guid> presetIds, string reason, IReadOnlyCollection<Guid>? usableAlternativePresetIds = null);

    /// <summary>
    /// Try to dequeue the oldest pending request that can be served by a server whose active
    /// preset is <paramref name="activePresetId"/>. A request with no resolved preset matches any
    /// server of <paramref name="modality"/>. Requests that don't match stay in their original order.
    /// </summary>
    bool TryDequeueMatching(
        Guid? activePresetId,
        out (RouteRequest Request, TaskCompletionSource<QueueLease> Tcs) item,
        EngineModality modality = EngineModality.Text);

    /// <summary>
    /// A snapshot of the pending requests, oldest first. Used by the dispatcher to notice a
    /// queued request targeting a different preset hosted by an idle server, so it can swap
    /// that server to the requested model instead of letting the request wait for its timeout.
    /// </summary>
    IReadOnlyList<RouteRequest> GetPendingRequests();

    bool HasPendingRequests { get; }

    /// <summary>Current number of requests waiting for a slot.</summary>
    int PendingCount { get; }
}
