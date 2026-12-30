using LR.Core.Models;
using LR.Core.Services;

namespace LR.Core.Tests.Services;

/// <summary>
/// Guards the per-server live throughput tracker used by the dashboard: phase transitions,
/// sliding-window rate, parallel aggregation, completion/failure handling and the stale guard.
/// A fake clock keeps the tests deterministic (no sleeps).
/// </summary>
public class LiveSpeedTrackerTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private static RouteResponse Completed(double? pp = null, int promptTokens = 0, double promptMs = 0, int generated = 0, double generationMs = 0) => new()
    {
        PromptTokensPerSecond = pp,
        PromptTokensProcessed = promptTokens,
        PromptProcessingMs = promptMs,
        GeneratedTokenCount = generated,
        GenerationMs = generationMs,
    };

    [Fact]
    public void PhaseTransitions_IdlePrefillingGeneratingIdle()
    {
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();
        var preset = Guid.NewGuid();

        Assert.Null(tracker.Snapshot().GetValueOrDefault(server));

        tracker.RequestStarted(server, preset);
        var prefilling = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Prefilling, prefilling.Phase);
        Assert.Equal(1, prefilling.ActiveRequests);
        Assert.Equal(preset, prefilling.PresetId);
        Assert.Equal(time.GetUtcNow(), prefilling.PhaseStartedAt);
        Assert.Null(prefilling.GenerationTokensPerSecond);
        Assert.Null(prefilling.PromptTokensPerSecond);

        time.Advance(TimeSpan.FromMilliseconds(100));
        tracker.FirstToken(server);
        var generating = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Generating, generating.Phase);
        Assert.Equal(time.GetUtcNow(), generating.PhaseStartedAt);

        tracker.AddTokens(server, 5);
        time.Advance(TimeSpan.FromSeconds(1));
        tracker.AddTokens(server, 5);

        var live = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(10.0, live.GenerationTokensPerSecond!.Value, precision: 3);

        var completedAt = time.GetUtcNow();
        tracker.RequestCompleted(server, Completed(pp: 1234, generated: 20, generationMs: 1000));

        var idle = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Idle, idle.Phase);
        Assert.Equal(0, idle.ActiveRequests);
        Assert.Null(idle.PhaseStartedAt);
        Assert.Null(idle.GenerationTokensPerSecond);
        Assert.Null(idle.PromptTokensPerSecond);
        Assert.Equal(1234, idle.LastPromptTokensPerSecond);
        Assert.Equal(20, idle.LastGenerationTokensPerSecond);
        Assert.Equal(completedAt, idle.LastCompletedAt);
    }

    [Fact]
    public void FirstTokens_DoNotCountSeparatelyFromChunks()
    {
        // FirstToken only transitions the phase; AddTokens is what feeds the rate.
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();

        tracker.RequestStarted(server, null);
        tracker.FirstToken(server);
        tracker.FirstToken(server); // repeated callback must not inflate the count

        time.Advance(TimeSpan.FromSeconds(1));
        tracker.AddTokens(server, 3);

        Assert.Equal(3.0, tracker.Snapshot().GetValueOrDefault(server)!.GenerationTokensPerSecond!.Value, precision: 3);
        Assert.Equal(1, tracker.Snapshot().GetValueOrDefault(server)!.ActiveRequests);
    }

    [Fact]
    public void LiveRate_UsesTwoSecondWindow_AndExpiresOldTokens()
    {
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();

        tracker.RequestStarted(server, null);
        tracker.FirstToken(server);

        tracker.AddTokens(server, 10);          // t = 0
        time.Advance(TimeSpan.FromSeconds(1));
        tracker.AddTokens(server, 10);          // t = 1

        // Both events are inside the 2 s window: 20 tokens over 1 s observed.
        Assert.Equal(20.0, tracker.Snapshot().GetValueOrDefault(server)!.GenerationTokensPerSecond!.Value, precision: 3);

        time.Advance(TimeSpan.FromSeconds(2.5)); // t = 3.5, both events outside the window

        var staleWindow = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Generating, staleWindow.Phase);
        Assert.Null(staleWindow.GenerationTokensPerSecond);
    }

    [Fact]
    public void LiveRate_UsesMinimum250msWindow()
    {
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();

        tracker.RequestStarted(server, null);
        tracker.FirstToken(server);
        tracker.AddTokens(server, 5);

        time.Advance(TimeSpan.FromMilliseconds(100));

        // 5 tokens / 0.25 s minimum, not 5 / 0.1 s.
        Assert.Equal(20.0, tracker.Snapshot().GetValueOrDefault(server)!.GenerationTokensPerSecond!.Value, precision: 3);
    }

    [Fact]
    public void ParallelRequests_AggregateTokensAndCounts()
    {
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();

        tracker.RequestStarted(server, null);
        tracker.FirstToken(server);             // request A generating

        tracker.RequestStarted(server, null);   // request B prefilling
        var mixed = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(2, mixed.ActiveRequests);
        Assert.Equal(LiveSpeedPhase.Generating, mixed.Phase);

        tracker.FirstToken(server);
        time.Advance(TimeSpan.FromSeconds(1));
        tracker.AddTokens(server, 6);           // A
        tracker.AddTokens(server, 4);           // B

        var generating = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(2, generating.ActiveRequests);
        Assert.Equal(10.0, generating.GenerationTokensPerSecond!.Value, precision: 3);

        tracker.RequestCompleted(server, Completed(pp: 100, generated: 10, generationMs: 1000));
        var oneLeft = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(1, oneLeft.ActiveRequests);
        Assert.Equal(LiveSpeedPhase.Generating, oneLeft.Phase);

        tracker.RequestCompleted(server, Completed(pp: 200, generated: 20, generationMs: 1000));
        var idle = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Idle, idle.Phase);
        Assert.Equal(0, idle.ActiveRequests);
        Assert.Equal(200, idle.LastPromptTokensPerSecond);
        Assert.Equal(20, idle.LastGenerationTokensPerSecond);
    }

    [Fact]
    public void CompletingGeneratingRequest_LeavesRemainingPrefillInPrefillingPhase()
    {
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();

        tracker.RequestStarted(server, null);
        tracker.FirstToken(server);             // A generating
        tracker.RequestStarted(server, null);   // B prefilling

        tracker.RequestCompleted(server, Completed(pp: 100, generated: 10, generationMs: 1000));

        var snapshot = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Prefilling, snapshot.Phase);
        Assert.Equal(1, snapshot.ActiveRequests);
        Assert.Null(snapshot.GenerationTokensPerSecond);
    }

    [Fact]
    public void CompletionStoresFallbackPpAndTg_AndPreservesThemWhileIdle()
    {
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();

        tracker.RequestStarted(server, null);
        tracker.RequestCompleted(server, Completed(promptTokens: 500, promptMs: 250, generated: 10, generationMs: 500));

        var idle = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(2000, idle.LastPromptTokensPerSecond);
        Assert.Equal(20, idle.LastGenerationTokensPerSecond);

        var completedAt = idle.LastCompletedAt;
        time.Advance(TimeSpan.FromMinutes(5));

        var later = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Idle, later.Phase);
        Assert.Equal(2000, later.LastPromptTokensPerSecond);
        Assert.Equal(20, later.LastGenerationTokensPerSecond);
        Assert.Equal(completedAt, later.LastCompletedAt);
    }

    [Fact]
    public void FailureReturnsToIdle_AndKeepsLastCompletedValues()
    {
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();

        tracker.RequestStarted(server, null);
        tracker.RequestCompleted(server, Completed(pp: 900, generated: 30, generationMs: 1000));
        var completedAt = tracker.Snapshot().GetValueOrDefault(server)!.LastCompletedAt;

        time.Advance(TimeSpan.FromSeconds(5));
        tracker.RequestStarted(server, null);
        tracker.FirstToken(server);
        tracker.AddTokens(server, 10);
        tracker.RequestFailed(server);

        var idle = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Idle, idle.Phase);
        Assert.Equal(0, idle.ActiveRequests);
        Assert.Null(idle.GenerationTokensPerSecond);
        Assert.Equal(900, idle.LastPromptTokensPerSecond);
        Assert.Equal(30, idle.LastGenerationTokensPerSecond);
        Assert.Equal(completedAt, idle.LastCompletedAt);
    }

    [Fact]
    public void CancellationAndDuplicateFailures_DoNotGoNegative()
    {
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();

        tracker.RequestStarted(server, null);
        tracker.RequestFailed(server);
        tracker.RequestFailed(server); // a late duplicate must not underflow

        var idle = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(0, idle.ActiveRequests);
        Assert.Equal(LiveSpeedPhase.Idle, idle.Phase);
    }

    [Fact]
    public void StaleActiveState_IsProjectedAsIdle()
    {
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();

        tracker.RequestStarted(server, null);
        tracker.FirstToken(server);
        tracker.AddTokens(server, 4);

        time.Advance(TimeSpan.FromSeconds(11));

        var snapshot = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Idle, snapshot.Phase);
        Assert.Equal(0, snapshot.ActiveRequests);
        Assert.Null(snapshot.PhaseStartedAt);
        Assert.Null(snapshot.GenerationTokensPerSecond);
    }

    [Fact]
    public void StaleState_ResumesLiveWhenATokenFinallyArrives()
    {
        // A genuinely long prefill can exceed the stale timeout; a later token should light the
        // server back up rather than permanently marking it idle.
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();

        tracker.RequestStarted(server, null);
        time.Advance(TimeSpan.FromSeconds(12));
        Assert.Equal(LiveSpeedPhase.Idle, tracker.Snapshot().GetValueOrDefault(server)!.Phase);

        tracker.FirstToken(server);
        tracker.AddTokens(server, 2);
        time.Advance(TimeSpan.FromMilliseconds(300));

        var resumed = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Generating, resumed.Phase);
        Assert.Equal(1, resumed.ActiveRequests);
        Assert.NotNull(resumed.GenerationTokensPerSecond);
    }

    [Fact]
    public void PresetChangeAndReset_ClearLastCompletedValues()
    {
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();
        var firstPreset = Guid.NewGuid();
        var secondPreset = Guid.NewGuid();

        tracker.RequestStarted(server, firstPreset);
        tracker.RequestCompleted(server, Completed(pp: 1000, generated: 20, generationMs: 1000));
        Assert.NotNull(tracker.Snapshot().GetValueOrDefault(server)!.LastPromptTokensPerSecond);

        tracker.RequestStarted(server, secondPreset);
        var switched = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(secondPreset, switched.PresetId);
        Assert.Null(switched.LastPromptTokensPerSecond);
        Assert.Null(switched.LastGenerationTokensPerSecond);
        Assert.Null(switched.LastCompletedAt);
        Assert.Equal(LiveSpeedPhase.Prefilling, switched.Phase);

        tracker.Reset(server);
        Assert.Null(tracker.Snapshot().GetValueOrDefault(server));
        Assert.DoesNotContain(server, tracker.Snapshot().Keys);
    }

    [Fact]
    public void Snapshot_IncludesEveryTrackedServer()
    {
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();

        tracker.RequestStarted(s1, null);
        tracker.RequestStarted(s2, null);
        tracker.FirstToken(s2);

        var snapshot = tracker.Snapshot();
        Assert.Equal(2, snapshot.Count);
        Assert.Equal(LiveSpeedPhase.Prefilling, snapshot[s1].Phase);
        Assert.Equal(LiveSpeedPhase.Generating, snapshot[s2].Phase);
    }

    [Fact]
    public void Heartbeat_KeepsLongPrefillPastTheStaleGuard()
    {
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();

        tracker.RequestStarted(server, null);
        var startedAt = tracker.Snapshot().GetValueOrDefault(server)!.PhaseStartedAt;

        // A multi-minute prefill, pulsing once every 5 s as the provider does.
        for (int i = 0; i < 24; i++)
        {
            time.Advance(TimeSpan.FromSeconds(5));
            tracker.Heartbeat(server);
        }

        var snapshot = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Prefilling, snapshot.Phase);
        Assert.Equal(1, snapshot.ActiveRequests);
        // The heartbeat refreshes activity only — the prefill's start time must not move.
        Assert.Equal(startedAt, snapshot.PhaseStartedAt);
    }

    [Fact]
    public void PrefillWithoutHeartbeat_ExpiresAfterTenSeconds()
    {
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();

        tracker.RequestStarted(server, null);

        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(LiveSpeedPhase.Prefilling, tracker.Snapshot().GetValueOrDefault(server)!.Phase);

        time.Advance(TimeSpan.FromSeconds(1));
        var stale = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Idle, stale.Phase);
        Assert.Equal(0, stale.ActiveRequests);
    }

    [Fact]
    public void Heartbeat_AfterCompletion_DoesNotResurrectAnIdleServer()
    {
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();

        tracker.RequestStarted(server, null);
        tracker.RequestCompleted(server, Completed(pp: 500, generated: 10, generationMs: 1000));
        var completedAt = tracker.Snapshot().GetValueOrDefault(server)!.LastCompletedAt;

        time.Advance(TimeSpan.FromSeconds(1));
        tracker.Heartbeat(server);

        var idle = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Idle, idle.Phase);
        Assert.Equal(0, idle.ActiveRequests);
        Assert.Null(idle.PhaseStartedAt);
        Assert.Equal(completedAt, idle.LastCompletedAt);
        Assert.Equal(500, idle.LastPromptTokensPerSecond);
    }

    [Fact]
    public void Heartbeat_ForUntrackedServer_IsANoOp()
    {
        var tracker = new LiveSpeedTracker(new FakeTimeProvider());

        tracker.Heartbeat(Guid.NewGuid());

        Assert.Empty(tracker.Snapshot());
    }

    [Fact]
    public void ReportedEnginePrefill_IsVisibleWhileActive_AndNeverBecomesLast()
    {
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();

        tracker.RequestStarted(server, null);
        tracker.ReportPromptTokensPerSecond(server, 342.3);

        var prefilling = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Prefilling, prefilling.Phase);
        Assert.Equal(342.3, prefilling.PromptTokensPerSecond!.Value, precision: 3);
        // The live engine rate must not leak into the last-completed slot.
        Assert.Null(prefilling.LastPromptTokensPerSecond);

        tracker.FirstToken(server);
        tracker.ReportPromptTokensPerSecond(server, 401.5);
        var generating = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Generating, generating.Phase);
        Assert.Equal(401.5, generating.PromptTokensPerSecond!.Value, precision: 3);
        Assert.Null(generating.LastPromptTokensPerSecond);

        tracker.RequestCompleted(server, Completed(pp: 1009, generated: 10, generationMs: 1000));

        var idle = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Idle, idle.Phase);
        Assert.Null(idle.PromptTokensPerSecond);
        Assert.Equal(1009, idle.LastPromptTokensPerSecond);
    }

    [Fact]
    public void ReportedEnginePrefill_NullOrNonPositive_ClearsWhileActive()
    {
        var tracker = new LiveSpeedTracker(new FakeTimeProvider());
        var server = Guid.NewGuid();

        tracker.RequestStarted(server, null);
        tracker.ReportPromptTokensPerSecond(server, 342.3);
        Assert.Equal(342.3, tracker.Snapshot().GetValueOrDefault(server)!.PromptTokensPerSecond!.Value, precision: 3);

        tracker.ReportPromptTokensPerSecond(server, null);
        Assert.Null(tracker.Snapshot().GetValueOrDefault(server)!.PromptTokensPerSecond);

        tracker.ReportPromptTokensPerSecond(server, 50);
        Assert.Equal(50, tracker.Snapshot().GetValueOrDefault(server)!.PromptTokensPerSecond!.Value, precision: 3);

        tracker.ReportPromptTokensPerSecond(server, 0);
        Assert.Null(tracker.Snapshot().GetValueOrDefault(server)!.PromptTokensPerSecond);
    }

    [Fact]
    public void ReportedEnginePrefill_ClearedOnFailureAndReset()
    {
        var tracker = new LiveSpeedTracker(new FakeTimeProvider());
        var server = Guid.NewGuid();

        tracker.RequestStarted(server, null);
        tracker.ReportPromptTokensPerSecond(server, 342.3);
        tracker.RequestFailed(server);

        var idle = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(LiveSpeedPhase.Idle, idle.Phase);
        Assert.Null(idle.PromptTokensPerSecond);

        // A late report after the request ended must not resurrect a live rate.
        tracker.ReportPromptTokensPerSecond(server, 342.3);
        Assert.Null(tracker.Snapshot().GetValueOrDefault(server)!.PromptTokensPerSecond);

        tracker.RequestStarted(server, null);
        tracker.ReportPromptTokensPerSecond(server, 200);
        tracker.Reset(server);
        Assert.Null(tracker.Snapshot().GetValueOrDefault(server));
    }

    [Fact]
    public void ReportedEnginePrefill_ForUntrackedServer_IsANoOp()
    {
        var tracker = new LiveSpeedTracker(new FakeTimeProvider());

        tracker.ReportPromptTokensPerSecond(Guid.NewGuid(), 342.3);

        Assert.Empty(tracker.Snapshot());
    }

    [Fact]
    public void ConcurrentTokenUpdates_AreThreadSafe()
    {
        var time = new FakeTimeProvider();
        var tracker = new LiveSpeedTracker(time);
        var server = Guid.NewGuid();

        const int streams = 8;
        for (int i = 0; i < streams; i++)
            tracker.RequestStarted(server, null);

        Parallel.For(0, streams * 100, _ => tracker.AddTokens(server, 1));

        var generating = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(streams, generating.ActiveRequests);
        Assert.Equal(LiveSpeedPhase.Generating, generating.Phase);
        Assert.NotNull(generating.GenerationTokensPerSecond);
        Assert.True(generating.GenerationTokensPerSecond > 0);

        for (int i = 0; i < streams; i++)
            tracker.RequestCompleted(server, Completed(pp: 100, generated: 10, generationMs: 1000));

        var idle = tracker.Snapshot().GetValueOrDefault(server)!;
        Assert.Equal(0, idle.ActiveRequests);
        Assert.Equal(LiveSpeedPhase.Idle, idle.Phase);
    }
}
