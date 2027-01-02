using System.Diagnostics;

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
        DateTimeOffset? deadline,
        DateTimeOffset enqueuedAt)
    {
        public RouteRequest Request { get; } = request;
        public TaskCompletionSource<QueueLease> Tcs { get; } = tcs;
        public DateTimeOffset? Deadline { get; } = deadline;
        public DateTimeOffset EnqueuedAt { get; } = enqueuedAt;
    }

    private readonly GatewaySettings _settings;
    private readonly RouterMetrics? _metrics;
    private readonly object _gate = new();
    private readonly List<Pending> _queue = [];
    private readonly SemaphoreSlim _wake = new(0);

    public RequestQueueService(GatewaySettings settings, RouterMetrics? metrics = null)
    {
        _settings = settings;
        _metrics = metrics;
    }

    public async Task<QueueLease> EnqueueAsync(RouteRequest request, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        var tcs = new TaskCompletionSource<QueueLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = _settings.QueueTimeoutSeconds > 0
            ? DateTimeOffset.UtcNow.AddSeconds(_settings.QueueTimeoutSeconds)
            : (DateTimeOffset?)null;
        var pending = new Pending(request, tcs, deadline, DateTimeOffset.UtcNow);

        lock (_gate)
        {
            if (_settings.MaxQueueSize > 0 && _queue.Count >= _settings.MaxQueueSize)
            {
                _metrics?.RecordQueueFailure("full", 0);
                throw new QueueFullException();
            }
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
            var lease = await tcs.Task;
            // Measure the actual enqueue -> admission wait (dispatcher admission, not the caller's
            // later backend call). AdmittedAt is stamped by the dispatcher.
            lease.QueueWaitMs = Math.Max(0, (lease.AdmittedAt - pending.EnqueuedAt).TotalMilliseconds);
            return lease;
        }
        catch (OperationCanceledException)
        {
            lock (_gate) _queue.Remove(pending);
            if (cancellationToken.IsCancellationRequested)
            {
                _metrics?.RecordQueueFailure("canceled", elapsed.Elapsed.TotalSeconds);
                throw;
            }
            _metrics?.RecordQueueFailure("timeout", elapsed.Elapsed.TotalSeconds);
            throw new QueueTimeoutException();
        }
    }

    public void ServerAvailable(Guid serverId) => _wake.Release();

    public void FailPendingForPreset(Guid presetId, string reason, IReadOnlyCollection<Guid>? usableAlternativePresetIds = null)
        => FailPendingForPresets([presetId], reason, usableAlternativePresetIds);

    /// <summary>
    /// Removes matching entries and completes their TCS with <see cref="ModelUnavailableException"/>.
    /// The entries are removed under the queue lock before the TCSs are completed, so the caller's
    /// timeout/cancellation registration (which removes the same entry under the lock) cannot leak
    /// an entry or lose the outcome: whichever completion wins the TCS, the other is a no-op and
    /// <see cref="EnqueueAsync"/> observes exactly one result.
    /// </summary>
    public void FailPendingForPresets(
        IReadOnlyCollection<Guid> presetIds,
        string reason,
        IReadOnlyCollection<Guid>? usableAlternativePresetIds = null)
    {
        if (presetIds.Count == 0)
            return;

        var targets = presetIds as ISet<Guid> ?? new HashSet<Guid>(presetIds);
        List<Pending> failed;
        lock (_gate)
        {
            failed = [];
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                var pending = _queue[i];
                if (!TargetsAny(pending.Request, targets))
                    continue;

                // Another replica of the same model is loaded and healthy — that one can serve
                // this request, so leave it queued instead of failing it.
                if (usableAlternativePresetIds is { Count: > 0 } alternatives
                    && pending.Request.CandidatePresetIds.Overlaps(alternatives))
                    continue;

                failed.Add(pending);
                _queue.RemoveAt(i);
            }
        }

        foreach (var pending in failed)
        {
            var modelName = string.IsNullOrWhiteSpace(pending.Request.ModelName)
                ? "model"
                : pending.Request.ModelName!;
            pending.Tcs.TrySetException(new ModelUnavailableException(modelName, reason));
        }
    }

    private static bool TargetsAny(RouteRequest request, ISet<Guid> presetIds)
    {
        if (request.PresetId is { } presetId && presetIds.Contains(presetId))
            return true;

        foreach (var candidateId in request.CandidatePresetIds)
        {
            if (presetIds.Contains(candidateId))
                return true;
        }

        return false;
    }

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

    public IReadOnlyList<RouteRequest> GetPendingRequests()
    {
        lock (_gate)
            return _queue.Select(p => p.Request).ToList();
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
