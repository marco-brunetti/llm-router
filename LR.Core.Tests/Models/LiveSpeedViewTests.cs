using LR.Core.Models;

namespace LR.Core.Tests.Models;

/// <summary>
/// Guards the projection the dashboard and the per-second server-load broadcast use: live PP is
/// never fabricated, prefill elapsed comes from the tracker's phase start, and last values from a
/// different preset are hidden.
/// </summary>
public class LiveSpeedViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 10, TimeSpan.Zero);
    private static readonly Guid PresetA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid PresetB = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static LiveSpeedSnapshot Snapshot(
        Guid? presetId,
        LiveSpeedPhase phase,
        double? pp = null,
        double? gen = null,
        double? lastPp = null,
        double? lastGen = null,
        DateTimeOffset? phaseStartedAt = null,
        DateTimeOffset? lastCompletedAt = null,
        int activeRequests = 0) =>
        new(Guid.NewGuid(), presetId, phase, pp, gen, lastPp, lastGen, phaseStartedAt, lastCompletedAt, activeRequests);

    [Fact]
    public void Prefilling_UsesPhaseStartForElapsed_AndShowsOnlyLastValues()
    {
        var completedAt = Now.AddSeconds(-15);
        var snapshot = Snapshot(
            PresetA,
            LiveSpeedPhase.Prefilling,
            lastPp: 1009,
            lastGen: 22.9,
            phaseStartedAt: Now.AddMilliseconds(-3200),
            lastCompletedAt: completedAt,
            activeRequests: 1);

        var view = LiveSpeedView.From(snapshot, PresetA, Now);

        Assert.Equal(LiveSpeedPhase.Prefilling, view.Phase);
        Assert.Equal(3200, view.PrefillElapsedMs);
        // A live PP rate does not exist during prefill; it must not be fabricated.
        Assert.Null(view.PpTps);
        Assert.Null(view.GenTps);
        Assert.Equal(1009, view.LastPpTps);
        Assert.Equal(22.9, view.LastGenTps);
        Assert.Equal(completedAt, view.LastCompletedAt);
    }

    [Fact]
    public void Generating_UsesLiveGenRate_AndKeepsLastPp()
    {
        var snapshot = Snapshot(
            PresetA,
            LiveSpeedPhase.Generating,
            gen: 28.4,
            lastPp: 1009,
            lastGen: 22.9,
            phaseStartedAt: Now.AddSeconds(-5),
            lastCompletedAt: Now.AddSeconds(-30),
            activeRequests: 1);

        var view = LiveSpeedView.From(snapshot, PresetA, Now);

        Assert.Equal(LiveSpeedPhase.Generating, view.Phase);
        Assert.Null(view.PpTps);
        Assert.Equal(28.4, view.GenTps);
        Assert.Equal(1009, view.LastPpTps);
        Assert.Equal(22.9, view.LastGenTps);
        // PhaseStartedAt now marks the start of generation, not the prefill.
        Assert.Null(view.PrefillElapsedMs);
    }

    [Fact]
    public void EngineReportedLivePp_IsExposed_WhileActive()
    {
        // PolyStrata reports the current request's prefill rate; the view must expose it as the
        // live PP while keeping the last completed value separate.
        var snapshot = Snapshot(
            PresetA,
            LiveSpeedPhase.Prefilling,
            pp: 342.3,
            lastPp: 1009,
            lastGen: 22.9,
            phaseStartedAt: Now.AddSeconds(-4),
            lastCompletedAt: Now.AddSeconds(-15),
            activeRequests: 1);

        var view = LiveSpeedView.From(snapshot, PresetA, Now);

        Assert.Equal(LiveSpeedPhase.Prefilling, view.Phase);
        Assert.Equal(342.3, view.PpTps!.Value, precision: 3);
        Assert.Equal(1009, view.LastPpTps);
        Assert.Equal(4000, view.PrefillElapsedMs);
    }

    [Fact]
    public void NoEngineLivePp_FallsBackToNullWhileActive()
    {
        var snapshot = Snapshot(
            PresetA,
            LiveSpeedPhase.Prefilling,
            lastPp: 1009,
            phaseStartedAt: Now.AddSeconds(-2),
            activeRequests: 1);

        var view = LiveSpeedView.From(snapshot, PresetA, Now);

        Assert.Null(view.PpTps);
        Assert.Equal(1009, view.LastPpTps);
    }

    [Fact]
    public void Idle_HidesEngineReportedPp()
    {
        var snapshot = Snapshot(
            PresetA,
            LiveSpeedPhase.Idle,
            pp: 342.3,
            lastPp: 1009,
            lastCompletedAt: Now.AddSeconds(-5));

        var view = LiveSpeedView.From(snapshot, PresetA, Now);

        Assert.Null(view.PpTps);
        Assert.Equal(1009, view.LastPpTps);
    }

    [Fact]
    public void Idle_KeepsLastCompletedValues_AndHasNoLiveValues()
    {
        var completedAt = Now.AddMinutes(-2);
        var snapshot = Snapshot(
            PresetA,
            LiveSpeedPhase.Idle,
            lastPp: 812,
            lastGen: 19.5,
            lastCompletedAt: completedAt);

        var view = LiveSpeedView.From(snapshot, PresetA, Now);

        Assert.Equal(LiveSpeedPhase.Idle, view.Phase);
        Assert.Null(view.PpTps);
        Assert.Null(view.GenTps);
        Assert.Null(view.PrefillElapsedMs);
        Assert.Equal(812, view.LastPpTps);
        Assert.Equal(19.5, view.LastGenTps);
        Assert.Equal(completedAt, view.LastCompletedAt);
    }

    [Fact]
    public void SnapshotFromAnotherPreset_IsHidden()
    {
        var snapshot = Snapshot(
            PresetB,
            LiveSpeedPhase.Generating,
            gen: 40,
            lastPp: 1234,
            lastGen: 30,
            phaseStartedAt: Now,
            lastCompletedAt: Now,
            activeRequests: 1);

        var view = LiveSpeedView.From(snapshot, PresetA, Now);

        Assert.Equal(LiveSpeedView.Empty, view);
        Assert.Equal(LiveSpeedPhase.Idle, view.Phase);
        Assert.Null(view.LastPpTps);
        Assert.Null(view.LastGenTps);
        Assert.Null(view.LastCompletedAt);
    }

    [Fact]
    public void NotRunning_HasIdlePhaseAndNoValues()
    {
        var snapshot = Snapshot(
            PresetA,
            LiveSpeedPhase.Generating,
            gen: 40,
            lastPp: 1234,
            lastGen: 30,
            phaseStartedAt: Now.AddSeconds(-1),
            lastCompletedAt: Now,
            activeRequests: 1);

        var view = LiveSpeedView.From(snapshot, PresetA, Now, isRunning: false);

        Assert.Equal(LiveSpeedView.Empty, view);
        Assert.Equal(LiveSpeedPhase.Idle, view.Phase);
    }

    [Fact]
    public void NoTrackerState_FallsBackToEmpty()
    {
        var view = LiveSpeedView.From(null, PresetA, Now);

        Assert.Equal(LiveSpeedView.Empty, view);
    }

    [Fact]
    public void NullActivePreset_DoesNotHideTrackedValues()
    {
        // Reattached providers can briefly lack an ActivePresetId; the tracker's own preset is
        // then the only source of truth and is safe to show.
        var completedAt = Now.AddSeconds(-5);
        var snapshot = Snapshot(
            null,
            LiveSpeedPhase.Idle,
            lastPp: 700,
            lastGen: 15,
            lastCompletedAt: completedAt);

        var view = LiveSpeedView.From(snapshot, null, Now);

        Assert.Equal(700, view.LastPpTps);
        Assert.Equal(15, view.LastGenTps);
        Assert.Equal(completedAt, view.LastCompletedAt);
    }
}
