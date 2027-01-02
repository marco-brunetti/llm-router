using System.Net.WebSockets;

using LR.Core.Models;

namespace LR.Core.Interfaces;

/// <summary>
/// A backend provider that can carry a bidirectional WebSocket session to its engine's
/// <c>/v1/realtime</c> endpoint (llama.cpp's native OpenAI-Realtime-style voice endpoint).
/// The gateway validates, routes and leases the server first; the provider only opens the
/// upstream socket to the running backend.
/// </summary>
public interface IRealtimeBackendProvider
{
    /// <summary>
    /// Opens a WebSocket to the running backend's <c>/v1/realtime</c> endpoint.
    /// </summary>
    /// <param name="preset">The active preset (its <see cref="ModelPreset.ApiKey"/>, if set, authenticates to the backend).</param>
    /// <param name="queryString">Backend query string, with or without a leading <c>?</c>.</param>
    /// <param name="subProtocols">Subprotocols the client offered, forwarded to the backend (optional).</param>
    /// <param name="cancellationToken">Cancels the upgrade attempt.</param>
    Task<WebSocket> ConnectRealtimeAsync(
        ModelPreset preset,
        string? queryString,
        IReadOnlyList<string>? subProtocols,
        CancellationToken cancellationToken);
}
