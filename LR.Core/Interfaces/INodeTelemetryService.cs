using LR.Core.Agents;
using LR.Core.Models;

namespace LR.Core.Interfaces;

/// <summary>
/// Stores and queries periodic hardware telemetry (CPU, memory, GPU) reported by remote agent nodes.
/// </summary>
public interface INodeTelemetryService
{
    /// <summary>
    /// Records a status snapshot as a telemetry sample for <paramref name="agentId"/> at <paramref name="timestamp"/>.
    /// </summary>
    Task RecordAsync(Guid agentId, AgentSystemInfo info, DateTimeOffset timestamp, CancellationToken ct = default);

    /// <summary>
    /// Returns the most recent sample for <paramref name="agentId"/>, or null when none has been recorded.
    /// </summary>
    Task<NodeTelemetryPoint?> GetLatestAsync(Guid agentId, CancellationToken ct = default);

    /// <summary>
    /// Returns samples for <paramref name="agentId"/> in <c>[from, to]</c>, ordered by timestamp.
    /// When there are more than <paramref name="maxPoints"/> samples, they are averaged into at
    /// most <paramref name="maxPoints"/> equal time buckets.
    /// </summary>
    Task<IReadOnlyList<NodeTelemetryPoint>> GetSeriesAsync(
        Guid agentId,
        DateTimeOffset from,
        DateTimeOffset to,
        int maxPoints = 360,
        CancellationToken ct = default);

    /// <summary>
    /// Deletes all samples with a timestamp strictly before <paramref name="cutoff"/>.
    /// Returns the number of deleted rows.
    /// </summary>
    Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default);
}
