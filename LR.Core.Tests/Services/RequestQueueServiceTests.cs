using LR.Core.Models;
using LR.Core.Services;

namespace LR.Core.Tests.Services;

public class RequestQueueServiceTests
{
    private static GatewaySettings Settings(int timeoutSeconds = 30, int maxQueue = 10) => new()
    {
        QueueTimeoutSeconds = timeoutSeconds,
        MaxQueueSize = maxQueue,
    };

    [Fact]
    public async Task Timeout_RemovesPendingRequest()
    {
        using var queue = new RequestQueueService(Settings(timeoutSeconds: 1));
        await Assert.ThrowsAsync<QueueTimeoutException>(() =>
            queue.EnqueueAsync(new RouteRequest { ModelName = "a" }, CancellationToken.None));

        Assert.False(queue.HasPendingRequests);
    }

    [Fact]
    public async Task Cancellation_RemovesPendingRequest()
    {
        using var queue = new RequestQueueService(Settings(timeoutSeconds: 30));
        using var cts = new CancellationTokenSource();
        var pending = queue.EnqueueAsync(new RouteRequest { ModelName = "a" }, cts.Token);
        Assert.True(queue.HasPendingRequests);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.False(queue.HasPendingRequests);
    }

    [Fact]
    public async Task Dequeue_RemovesOnlyMatchingRequest()
    {
        using var queue = new RequestQueueService(Settings());
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        _ = queue.EnqueueAsync(new RouteRequest { ModelName = "a", PresetId = a }, CancellationToken.None);
        _ = queue.EnqueueAsync(new RouteRequest { ModelName = "b", PresetId = b }, CancellationToken.None);

        Assert.True(queue.TryDequeueMatching(b, out var item));
        Assert.Equal(b, item.Request.PresetId);
        Assert.True(queue.HasPendingRequests);
        Assert.True(queue.TryDequeueMatching(a, out _));
        Assert.False(queue.HasPendingRequests);
    }

    [Fact]
    public async Task Dequeue_MatchesAnyCandidatePreset()
    {
        using var queue = new RequestQueueService(Settings());
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var unrelated = Guid.NewGuid();
        var request = new RouteRequest { ModelName = "a", PresetId = first };
        request.CandidatePresetIds.Add(first);
        request.CandidatePresetIds.Add(second);

        _ = queue.EnqueueAsync(request, CancellationToken.None);
        Assert.False(queue.TryDequeueMatching(unrelated, out _));
        Assert.True(queue.TryDequeueMatching(second, out var item));
        Assert.Same(request, item.Request);
        Assert.False(queue.HasPendingRequests);
    }

    [Fact]
    public async Task GetPendingRequests_ReturnsOrderedSnapshot_WithoutRemovingItems()
    {
        using var queue = new RequestQueueService(Settings());
        var first = new RouteRequest { ModelName = "a", PresetId = Guid.NewGuid() };
        var second = new RouteRequest { ModelName = "b", PresetId = Guid.NewGuid() };
        _ = queue.EnqueueAsync(first, CancellationToken.None);
        _ = queue.EnqueueAsync(second, CancellationToken.None);

        var snapshot = queue.GetPendingRequests();

        Assert.Equal([first, second], snapshot);
        Assert.Equal(2, queue.PendingCount);
        Assert.True(queue.TryDequeueMatching(second.PresetId, out _));
        Assert.Equal([first], queue.GetPendingRequests());
    }

    [Fact]
    public async Task FullQueue_ThrowsQueueFull()
    {
        using var queue = new RequestQueueService(Settings(maxQueue: 1));
        _ = queue.EnqueueAsync(new RouteRequest { ModelName = "a" }, CancellationToken.None);
        await Assert.ThrowsAsync<QueueFullException>(() =>
            queue.EnqueueAsync(new RouteRequest { ModelName = "b" }, CancellationToken.None));
    }

    [Fact]
    public async Task FailPendingForPreset_FailsMatchingRequest_AndLeavesUnrelatedQueued()
    {
        using var queue = new RequestQueueService(Settings());
        var failed = Guid.NewGuid();
        var other = Guid.NewGuid();
        var pending = queue.EnqueueAsync(new RouteRequest { ModelName = "a", PresetId = failed }, CancellationToken.None);
        var unrelated = new RouteRequest { ModelName = "b", PresetId = other };
        _ = queue.EnqueueAsync(unrelated, CancellationToken.None);

        queue.FailPendingForPreset(failed, "cold start failed");

        var ex = await Assert.ThrowsAsync<ModelUnavailableException>(() => pending);
        Assert.Equal("a", ex.ModelName);
        Assert.Equal("cold start failed", ex.Message);
        Assert.Equal(1, queue.PendingCount);
        Assert.True(queue.TryDequeueMatching(other, out var item));
        Assert.Same(unrelated, item.Request);
        Assert.False(queue.HasPendingRequests);
    }

    [Fact]
    public async Task FailPendingForPreset_MatchesReplicaPool()
    {
        using var queue = new RequestQueueService(Settings());
        var failed = Guid.NewGuid();
        var sibling = Guid.NewGuid();
        var request = new RouteRequest { ModelName = "a", PresetId = failed };
        request.CandidatePresetIds.Add(failed);
        request.CandidatePresetIds.Add(sibling);
        var pending = queue.EnqueueAsync(request, CancellationToken.None);

        queue.FailPendingForPreset(sibling, "replica crashed");

        await Assert.ThrowsAsync<ModelUnavailableException>(() => pending);
        Assert.False(queue.HasPendingRequests);
    }

    [Fact]
    public async Task FailPendingForPreset_KeepsRequestWhenAnotherReplicaCanServe()
    {
        using var queue = new RequestQueueService(Settings());
        var failed = Guid.NewGuid();
        var alternative = Guid.NewGuid();
        var request = new RouteRequest { ModelName = "a", PresetId = failed };
        request.CandidatePresetIds.Add(failed);
        request.CandidatePresetIds.Add(alternative);
        _ = queue.EnqueueAsync(request, CancellationToken.None);

        queue.FailPendingForPreset(failed, "primary failed", usableAlternativePresetIds: [alternative]);

        Assert.Equal(1, queue.PendingCount);
        Assert.True(queue.TryDequeueMatching(alternative, out var item));
        Assert.Same(request, item.Request);
    }

    [Fact]
    public async Task FailPendingForPreset_DoesNotTouchUnrelatedPreset()
    {
        using var queue = new RequestQueueService(Settings());
        var queued = Guid.NewGuid();
        var request = new RouteRequest { ModelName = "a", PresetId = queued };
        _ = queue.EnqueueAsync(request, CancellationToken.None);

        queue.FailPendingForPreset(Guid.NewGuid(), "unrelated failure");

        Assert.Equal(1, queue.PendingCount);
        Assert.True(queue.TryDequeueMatching(queued, out _));
    }

    [Fact]
    public async Task EnqueueAsync_MeasuresQueueWait_AndTimeoutRecordsMetrics()
    {
        var metrics = new RouterMetrics();
        using var queue = new RequestQueueService(Settings(timeoutSeconds: 1), metrics);
        var pending = queue.EnqueueAsync(new RouteRequest { ModelName = "a" }, CancellationToken.None);
        Assert.True(queue.TryDequeueMatching(null, out var item));

        var lease = new QueueLease
        {
            Server = new ServerInstance { Name = "server" },
            SlotLease = ServerConcurrencyLimiter.NoopLease,
        };
        item.Tcs.SetResult(lease);
        var granted = await pending;
        Assert.True(granted.QueueWaitMs >= 0);

        await Assert.ThrowsAsync<QueueTimeoutException>(() =>
            queue.EnqueueAsync(new RouteRequest { ModelName = "b" }, CancellationToken.None));

        var text = metrics.Render();
        Assert.Contains("lr_queue_rejected_total{reason=\"timeout\"} 1", text);
        Assert.Contains("lr_queue_wait_seconds_count{preset=\"unresolved\",outcome=\"timeout\"} 1", text);
    }

    [Fact]
    public async Task FailPendingForPresets_FailsEachRequestOnce_AndIsIdempotent()
    {
        using var queue = new RequestQueueService(Settings());
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var pendingA = queue.EnqueueAsync(new RouteRequest { ModelName = "a", PresetId = a }, CancellationToken.None);
        var pendingB = queue.EnqueueAsync(new RouteRequest { ModelName = "b", PresetId = b }, CancellationToken.None);

        queue.FailPendingForPresets([a, b], "both replicas failed");

        await Assert.ThrowsAsync<ModelUnavailableException>(() => pendingA);
        await Assert.ThrowsAsync<ModelUnavailableException>(() => pendingB);
        Assert.False(queue.HasPendingRequests);

        // A second notification must not throw or resurrect anything.
        queue.FailPendingForPresets([a, b], "both replicas failed");
        Assert.False(queue.HasPendingRequests);
    }
}
