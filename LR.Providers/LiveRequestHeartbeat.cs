using LR.Core.Interfaces;

namespace LR.Providers;

/// <summary>
/// Keeps one server's live-throughput state fresh while a single request is in flight. The live
/// tracker's stale guard projects an active server as idle after 10 s without an update; a real
/// prefill can take minutes (a 390k-token prompt), so the provider pulses
/// <see cref="ILiveSpeedTracker.Heartbeat"/> every few seconds until the request finishes.
///
/// One instance (and one lightweight loop) belongs to one request. Dispose it from every exit
/// path — completion, failure, cancellation — and it stops the loop; the loop is also linked to
/// the request's cancellation token so an abandoned request stops pulsing on its own.
/// </summary>
public sealed class LiveRequestHeartbeat : IDisposable
{
    /// <summary>How often in-flight requests refresh the tracker.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(5);

    private readonly TaskCompletionSource _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    /// <summary>
    /// Starts the heartbeat loop, or does nothing when either input is missing (tracking is
    /// best-effort and must never fail a request).
    /// </summary>
    public LiveRequestHeartbeat(
        ILiveSpeedTracker? tracker,
        Guid? serverId,
        TimeSpan? interval = null,
        CancellationToken cancellationToken = default)
    {
        if (tracker is null || serverId is not Guid id)
            return;

        _ = RunAsync(tracker, id, interval ?? DefaultInterval, cancellationToken);
    }

    private async Task RunAsync(ILiveSpeedTracker tracker, Guid serverId, TimeSpan interval, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var delay = Task.Delay(interval, cancellationToken);
                if (await Task.WhenAny(delay, _stop.Task).ConfigureAwait(false) != delay)
                    return; // disposed: request finished, failed or was cancelled

                await delay.ConfigureAwait(false);

                // Tracker calls sit off the request's critical path and must stay exception-safe.
                try
                {
                    tracker.Heartbeat(serverId);
                }
                catch
                {
                    // Best-effort.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the request was cancelled or the caller went away.
        }
        catch
        {
            // A heartbeat loop can never be allowed to surface anywhere.
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _stop.TrySetResult();
    }
}
