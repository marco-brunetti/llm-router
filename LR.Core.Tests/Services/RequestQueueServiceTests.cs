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
    public async Task FullQueue_ThrowsQueueFull()
    {
        using var queue = new RequestQueueService(Settings(maxQueue: 1));
        _ = queue.EnqueueAsync(new RouteRequest { ModelName = "a" }, CancellationToken.None);
        await Assert.ThrowsAsync<QueueFullException>(() =>
            queue.EnqueueAsync(new RouteRequest { ModelName = "b" }, CancellationToken.None));
    }
}
