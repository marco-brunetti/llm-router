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
    /// Try to dequeue the oldest pending request that can be served by a server whose active
    /// preset is <paramref name="activePresetId"/>. A request with no resolved preset matches any
    /// server of <paramref name="modality"/>. Requests that don't match stay in their original order.
    /// </summary>
    bool TryDequeueMatching(
        Guid? activePresetId,
        out (RouteRequest Request, TaskCompletionSource<QueueLease> Tcs) item,
        EngineModality modality = EngineModality.Text);

    bool HasPendingRequests { get; }

    /// <summary>Current number of requests waiting for a slot.</summary>
    int PendingCount { get; }
}
