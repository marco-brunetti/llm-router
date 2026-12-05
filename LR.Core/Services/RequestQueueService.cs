using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Core.Services;

/// <summary>
/// In-memory FIFO queue used when every matching server is busy. Entries are removed under a lock
/// so a timeout/cancel cannot leave a request behind and a dispatcher scan cannot lose items.
/// </summary>
public sealed class RequestQueueService : IRequestQueueService, IDisposable
{
    private sealed class Pending(
        RouteRequest request,
        TaskCompletionSource<QueueLease> tcs,
        DateTimeOffset? deadline)
    {
        public RouteRequest Request { get; } = request;
        public TaskCompletionSource<QueueLease> Tcs { get; } = tcs;
        public DateTimeOffset? Deadline { get; } = deadline;
    }

    private readonly GatewaySettings _settings;
    private readonly object _gate = new();
    private readonly List<Pending> _queue = [];
    private readonly SemaphoreSlim _wake = new(0);

    public RequestQueueService(GatewaySettings settings)
    {
        _settings = settings;
    }

    public async Task<QueueLease> EnqueueAsync(RouteRequest request, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<QueueLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = _settings.QueueTimeoutSeconds > 0
            ? DateTimeOffset.UtcNow.AddSeconds(_settings.QueueTimeoutSeconds)
            : (DateTimeOffset?)null;
        var pending = new Pending(request, tcs, deadline);

        lock (_gate)
        {
            if (_settings.MaxQueueSize > 0 && _queue.Count >= _settings.MaxQueueSize)
                throw new QueueFullException();
            _queue.Add(pending);
        }
        _wake.Release();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_settings.QueueTimeoutSeconds > 0)
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(_settings.QueueTimeoutSeconds));

        using var registration = timeoutCts.Token.Register(() =>
        {
            lock (_gate) _queue.Remove(pending);
            tcs.TrySetCanceled(timeoutCts.Token);
        });

        try
        {
            return await tcs.Task;
        }
        catch (OperationCanceledException)
        {
            lock (_gate) _queue.Remove(pending);
            if (cancellationToken.IsCancellationRequested)
                throw;
            throw new QueueTimeoutException();
        }
    }

    public void ServerAvailable(Guid serverId) => _wake.Release();

    public bool TryDequeueMatching(
        Guid? activePresetId,
        out (RouteRequest Request, TaskCompletionSource<QueueLease> Tcs) item,
        EngineModality modality = EngineModality.Text)
    {
        lock (_gate)
        {
            for (int i = 0; i < _queue.Count; i++)
            {
                var candidate = _queue[i];
                if (candidate.Request.Modality == modality
                    && MatchesPreset(candidate.Request, activePresetId))
                {
                    _queue.RemoveAt(i);
                    item = (candidate.Request, candidate.Tcs);
                    return true;
                }
            }
        }

        item = default!;
        return false;
    }

    /// <summary>
    /// A request with a resolved replica pool may be admitted by any preset in that pool. A
    /// request without one keeps the old exact-id/null behaviour (null = any server).
    /// </summary>
    private static bool MatchesPreset(RouteRequest request, Guid? activePresetId)
    {
        if (request.CandidatePresetIds.Count > 0)
            return activePresetId.HasValue && request.CandidatePresetIds.Contains(activePresetId.Value);

        return request.PresetId is null || request.PresetId == activePresetId;
    }

    public bool HasPendingRequests => PendingCount > 0;

    public int PendingCount
    {
        get { lock (_gate) return _queue.Count; }
    }

    public void Dispose()
    {
        List<Pending> pending;
        lock (_gate)
        {
            pending = [.. _queue];
            _queue.Clear();
        }
        foreach (var item in pending)
            item.Tcs.TrySetCanceled();
        _wake.Dispose();
    }
}
