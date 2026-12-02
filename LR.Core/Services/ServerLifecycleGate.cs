using System.Collections.Concurrent;

namespace LR.Core.Services;

/// <summary>
/// Process-wide per-server serialization for start/restart transitions. Requests that arrive while
/// a cold start is in flight must not launch a second process for the same instance.
/// </summary>
public sealed class ServerLifecycleGate
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    public async Task<IDisposable> AcquireAsync(Guid serverId, CancellationToken cancellationToken = default)
    {
        var gate = _gates.GetOrAdd(serverId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                gate.Release();
        }
    }
}
