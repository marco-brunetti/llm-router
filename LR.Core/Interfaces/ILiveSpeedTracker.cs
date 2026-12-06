using LR.Core.Models;

namespace LR.Core.Interfaces;

/// <summary>
/// Tracks in-flight request phases and generation throughput per server. Implementations are
/// singletons and shared by every provider instance, so parallel streams on the same server are
/// aggregated. All calls must be cheap, thread-safe and non-throwing: they sit in the request
/// path and must never fail inference.
/// </summary>
public interface ILiveSpeedTracker
{
    /// <summary>Marks the start of a request. The server moves to <see cref="LiveSpeedPhase.Prefilling"/>.</summary>
    void RequestStarted(Guid serverId, Guid? presetId);

    /// <summary>Marks that a request produced its first output token; the server enters generating.</summary>
    void FirstToken(Guid serverId);

    /// <summary>Adds a token delta (across all requests on the server) to the sliding window.</summary>
    void AddTokens(Guid serverId, int tokens);

    /// <summary>
    /// Refreshes the server's last-activity timestamp while it has active requests, without
    /// changing the phase. Providers send this every few seconds during a request so a long
    /// prefill (minutes on a very large prompt) is not projected as idle by the stale guard.
    /// A heartbeat with no active request is a no-op, as is one for an untracked server.
    /// </summary>
    void Heartbeat(Guid serverId);

    /// <summary>
    /// Publishes the engine-reported prompt-processing rate for the current request (e.g.
    /// PolyStrata's <c>live.prefill_tok_s_mean</c>). It updates the live PP only while the server
    /// has active requests and never overwrites the last completed rate; a null or non-positive
    /// value clears the live rate. A call for an idle or untracked server is a no-op (and clears
    /// any stale live rate).
    /// </summary>
    void ReportPromptTokensPerSecond(Guid serverId, double? value);

    /// <summary>
    /// Marks a request complete, storing the last prefill/generation rates from the final response.
    /// The server returns to idle when the last in-flight request finishes.
    /// </summary>
    void RequestCompleted(Guid serverId, RouteResponse response);

    /// <summary>
    /// Marks a request finished without a usable response (error, cancellation). The server returns
    /// to idle when the last in-flight request finishes; last completed values are kept.
    /// </summary>
    void RequestFailed(Guid serverId);

    /// <summary>Forgets everything for a server (stop, start, active-preset change).</summary>
    void Reset(Guid serverId);

    /// <summary>Current snapshot for one server, or null if it has never been tracked.</summary>
    LiveSpeedSnapshot? Get(Guid serverId);

    /// <summary>Snapshot of every tracked server.</summary>
    IReadOnlyDictionary<Guid, LiveSpeedSnapshot> Snapshot();
}
