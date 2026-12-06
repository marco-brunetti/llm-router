using LR.Providers.LlamaCpp;

namespace LR.Core.Tests.Providers;

/// <summary>
/// Guards the delta/rate arithmetic behind llama.cpp's live prefill display: a cumulative counter
/// only yields a rate while it advances, an unchanged counter must retain the request's last
/// measured rate, and a reset or idle gap must never produce a bogus value.
/// </summary>
public class LlamaCppPrefillRateTrackerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FirstSample_OnlyEstablishesTheBaseline()
    {
        var tracker = new LlamaCppPrefillRateTracker();

        Assert.Null(tracker.Observe(1000, T0));
        Assert.Null(tracker.LastRate);
    }

    [Fact]
    public void AdvancingCounter_ReportsDeltaOverElapsedSeconds()
    {
        var tracker = new LlamaCppPrefillRateTracker();
        tracker.Observe(1000, T0);

        double? rate = tracker.Observe(2000, T0.AddSeconds(2));

        Assert.Equal(500, rate!.Value, precision: 6);
        Assert.Equal(500, tracker.LastRate!.Value, precision: 6);
    }

    [Fact]
    public void UnchangedCounter_ReportsNothingButRetainsTheLastRate()
    {
        var tracker = new LlamaCppPrefillRateTracker();
        tracker.Observe(1000, T0);
        tracker.Observe(2000, T0.AddSeconds(2));

        // Generation: prompt tokens stop advancing.
        Assert.Null(tracker.Observe(2000, T0.AddSeconds(3)));
        Assert.Null(tracker.Observe(2000, T0.AddSeconds(4)));

        Assert.Equal(500, tracker.LastRate!.Value, precision: 6);
    }

    [Fact]
    public void CounterReset_RebaselinesWithoutReportingBogusRate()
    {
        var tracker = new LlamaCppPrefillRateTracker();
        tracker.Observe(1000, T0);
        tracker.Observe(2000, T0.AddSeconds(2));

        // Server restarted and the counter went back to zero.
        Assert.Null(tracker.Observe(10, T0.AddSeconds(3)));
        Assert.Null(tracker.LastRate);

        // The new baseline is the reset value.
        Assert.Equal(245, tracker.Observe(500, T0.AddSeconds(5))!.Value, precision: 6);
    }

    [Fact]
    public void IdleGap_RebaselinesInsteadOfFoldingIdleTimeIntoTheNextPrefill()
    {
        var tracker = new LlamaCppPrefillRateTracker();
        tracker.Observe(1000, T0);
        tracker.Observe(2000, T0.AddSeconds(2));

        // Five idle minutes, then a new request processes 9000 tokens over the next second. The
        // rate must describe that one second, not the whole idle period.
        Assert.Null(tracker.Observe(3000, T0.AddMinutes(5)));
        Assert.Null(tracker.LastRate);

        Assert.Equal(9000, tracker.Observe(12000, T0.AddMinutes(5).AddSeconds(1))!.Value, precision: 6);
    }

    [Fact]
    public void NonPositiveElapsedTime_ReportsNothing()
    {
        var tracker = new LlamaCppPrefillRateTracker();
        tracker.Observe(1000, T0);

        Assert.Null(tracker.Observe(2000, T0));
        Assert.Null(tracker.LastRate);
    }

    [Fact]
    public void Reset_ForgetsBaselineAndRetainedRate()
    {
        var tracker = new LlamaCppPrefillRateTracker();
        tracker.Observe(1000, T0);
        tracker.Observe(2000, T0.AddSeconds(2));
        Assert.NotNull(tracker.LastRate);

        tracker.Reset();

        Assert.Null(tracker.LastRate);
        Assert.Null(tracker.Observe(2000, T0.AddSeconds(3)));
    }
}
