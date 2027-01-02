namespace LR.Core.Models;

/// <summary>
/// A queued request that has been admitted to a server. The handler sends the request through the
/// provider and disposes <see cref="SlotLease"/> when it finishes.
/// </summary>
public sealed class QueueLease : IDisposable
{
    public required ServerInstance Server { get; init; }
    public required IDisposable SlotLease { get; init; }
    public Guid? PresetId { get; init; }
    public DateTimeOffset AdmittedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Time from enqueue to admission in milliseconds; set by the queue service.</summary>
    public double QueueWaitMs { get; set; }

    public void Dispose() => SlotLease.Dispose();
}
