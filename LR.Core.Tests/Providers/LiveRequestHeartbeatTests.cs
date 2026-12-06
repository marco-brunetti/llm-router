using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Providers;

namespace LR.Core.Tests.Providers;

/// <summary>
/// Guards the per-request heartbeat loop that keeps a long prefill in the live tracker's
/// <c>Prefilling</c> phase. Uses a counting tracker and short intervals so the tests stay fast
/// and do not depend on wall-clock seconds.
/// </summary>
public class LiveRequestHeartbeatTests
{
    private sealed class CountingTracker : ILiveSpeedTracker
    {
        private int _beats;

        public int Beats => Volatile.Read(ref _beats);

        public void Heartbeat(Guid serverId) => Interlocked.Increment(ref _beats);

        public void RequestStarted(Guid serverId, Guid? presetId) { }

        public void FirstToken(Guid serverId) { }

        public void AddTokens(Guid serverId, int tokens) { }

        public void ReportPromptTokensPerSecond(Guid serverId, double? value) { }

        public void RequestCompleted(Guid serverId, RouteResponse response) { }

        public void RequestFailed(Guid serverId) { }

        public void Reset(Guid serverId) { }

        public LiveSpeedSnapshot? Get(Guid serverId) => null;

        public IReadOnlyDictionary<Guid, LiveSpeedSnapshot> Snapshot() =>
            new Dictionary<Guid, LiveSpeedSnapshot>();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail(because);
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Heartbeat_PulsesPeriodically_AndStopsOnDispose()
    {
        var tracker = new CountingTracker();
        var heartbeat = new LiveRequestHeartbeat(tracker, Guid.NewGuid(), TimeSpan.FromMilliseconds(20));

        await WaitUntilAsync(() => tracker.Beats > 0, "the heartbeat loop never fired");

        heartbeat.Dispose();

        // Let a beat that was already in flight land, then confirm the loop is gone.
        await Task.Delay(100);
        int settled = tracker.Beats;
        await Task.Delay(200);
        Assert.Equal(settled, tracker.Beats);
    }

    [Fact]
    public async Task Heartbeat_StopsWhenTheRequestTokenIsCancelled()
    {
        var tracker = new CountingTracker();
        using var request = new CancellationTokenSource();
        using var heartbeat = new LiveRequestHeartbeat(tracker, Guid.NewGuid(), TimeSpan.FromMilliseconds(20), request.Token);

        await WaitUntilAsync(() => tracker.Beats > 0, "the heartbeat loop never fired");

        request.Cancel();
        await Task.Delay(100);
        int settled = tracker.Beats;
        await Task.Delay(200);
        Assert.Equal(settled, tracker.Beats);
    }

    [Fact]
    public async Task Heartbeat_WithoutATrackerOrServer_IsInert()
    {
        using var noTracker = new LiveRequestHeartbeat(null, Guid.NewGuid(), TimeSpan.FromMilliseconds(10));
        using var noServer = new LiveRequestHeartbeat(new CountingTracker(), null, TimeSpan.FromMilliseconds(10));

        await Task.Delay(50);
    }
}
