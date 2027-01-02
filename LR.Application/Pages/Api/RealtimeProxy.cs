using System.Buffers;
using System.Net.WebSockets;

namespace LR.Application.Pages.Api;

/// <summary>Limits for one proxied realtime WebSocket session.</summary>
public sealed record RealtimeProxyOptions
{
    /// <summary>
    /// Close the session when no frame has crossed either direction for this long. Null/zero
    /// disables the idle timeout.
    /// </summary>
    public TimeSpan? IdleTimeout { get; init; }

    /// <summary>Maximum session lifetime. Null/zero disables the cap.</summary>
    public TimeSpan? MaxDuration { get; init; }

    /// <summary>
    /// Maximum size of a single WebSocket message (sum of its fragments). Larger messages are
    /// rejected with close status <see cref="WebSocketCloseStatus.MessageTooBig"/> instead of
    /// buffering unbounded audio data. Default: 16 MiB.
    /// </summary>
    public int MaxMessageBytes { get; init; } = 16 * 1024 * 1024;
}

/// <summary>
/// Metadata for a finished realtime session — counts and close status only, never frame contents.
/// </summary>
public sealed record RealtimeSessionStats(
    long ClientToBackendMessages,
    long ClientToBackendBinaryMessages,
    long ClientToBackendBytes,
    long BackendToClientMessages,
    long BackendToClientBinaryMessages,
    long BackendToClientBytes,
    WebSocketCloseStatus? ClientCloseStatus,
    WebSocketCloseStatus? BackendCloseStatus,
    string? CloseReason,
    bool MaxDurationExceeded,
    bool IdleTimeoutExceeded,
    bool MessageTooLarge,
    bool ClientAborted);

/// <summary>
/// The bidirectional frame pump between the client's WebSocket and the backend's
/// <c>/v1/realtime</c> socket. Text and binary frames are forwarded as they arrive (fragments
/// included), each direction independently, with message-size, idle and maximum-duration limits.
/// It deliberately logs/counts no payload contents: audio and transcripts never leave the sockets.
/// </summary>
public static class RealtimeProxy
{
    private const int BufferSize = 16 * 1024;

    public static async Task<RealtimeSessionStats> PumpAsync(
        WebSocket client,
        WebSocket backend,
        RealtimeProxyOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new RealtimeProxyOptions();
        var state = new SessionState(options.MaxMessageBytes);
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var maxCts = new CancellationTokenSource();
        using var idleCts = new CancellationTokenSource();

        bool maxElapsed = false, idleElapsed = false;

        void OnIdle()
        {
            idleElapsed = true;
            try { sessionCts.Cancel(); } catch (ObjectDisposedException) { }
        }
        void OnMax()
        {
            maxElapsed = true;
            try { sessionCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        using var idleReg = idleCts.Token.Register(OnIdle);
        using var maxReg = maxCts.Token.Register(OnMax);

        void Touch()
        {
            if (options.IdleTimeout is { } idle && idle > TimeSpan.Zero)
            {
                try { idleCts.CancelAfter(idle); }
                catch (ObjectDisposedException) { }
            }
        }

        if (options.MaxDuration is { } max && max > TimeSpan.Zero)
            maxCts.CancelAfter(max);
        Touch();

        var toBackend = PumpDirectionAsync(client, backend, fromClient: true, state, Touch, sessionCts.Token);
        var toClient = PumpDirectionAsync(backend, client, fromClient: false, state, Touch, sessionCts.Token);

        await Task.WhenAny(toBackend, toClient).ConfigureAwait(false);

        // One side closed, errored or hit a limit: stop the other direction and tear both down.
        try { idleCts.CancelAfter(Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
        try { maxCts.CancelAfter(Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
        try { sessionCts.Cancel(); } catch (ObjectDisposedException) { }
        try { await Task.WhenAll(toBackend, toClient).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }

        var closeStatus = state.ClientCloseStatus ?? state.BackendCloseStatus
            ?? (state.MessageTooLarge ? WebSocketCloseStatus.MessageTooBig : WebSocketCloseStatus.NormalClosure);
        var closeReason = state.CloseReason
            ?? (state.MessageTooLarge ? "message too large" : maxElapsed ? "session time limit" : idleElapsed ? "idle timeout" : "session closed");

        await CloseQuietlyAsync(client, closeStatus, closeReason).ConfigureAwait(false);
        await CloseQuietlyAsync(backend, closeStatus, closeReason).ConfigureAwait(false);

        return state.ToStats(maxElapsed, idleElapsed, cancellationToken.IsCancellationRequested);
    }

    private static async Task PumpDirectionAsync(
        WebSocket source,
        WebSocket target,
        bool fromClient,
        SessionState state,
        Action touch,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        long messageBytes = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested
                   && source.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                WebSocketReceiveResult result;
                try
                {
                    result = await source.ReceiveAsync(new ArraySegment<byte>(buffer, 0, BufferSize), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (WebSocketException) { break; }
                catch (IOException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (InvalidOperationException) { break; }

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    state.RecordClose(fromClient, result.CloseStatus, result.CloseStatusDescription);
                    var status = result.CloseStatus is null or WebSocketCloseStatus.Empty
                        ? WebSocketCloseStatus.NormalClosure
                        : result.CloseStatus.Value;
                    await TryCloseOutputAsync(target, status, "").ConfigureAwait(false);
                    break;
                }

                touch();
                messageBytes += result.Count;
                if (messageBytes > state.MaxMessageBytes)
                {
                    state.MessageTooLarge = true;
                    await TryCloseOutputAsync(source, WebSocketCloseStatus.MessageTooBig, "message too large").ConfigureAwait(false);
                    await TryCloseOutputAsync(target, WebSocketCloseStatus.MessageTooBig, "message too large").ConfigureAwait(false);
                    break;
                }

                try
                {
                    await target.SendAsync(
                        buffer.AsMemory(0, result.Count),
                        result.MessageType,
                        result.EndOfMessage,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (WebSocketException) { break; }
                catch (IOException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (InvalidOperationException) { break; }

                if (result.EndOfMessage)
                {
                    state.RecordMessage(fromClient, result.MessageType, messageBytes);
                    messageBytes = 0;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task CloseQuietlyAsync(WebSocket socket, WebSocketCloseStatus status, string reason)
    {
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await socket.CloseOutputAsync(status, TruncateReason(reason), cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best effort — the socket is going away either way.
            }
        }
    }

    private static async Task TryCloseOutputAsync(WebSocket socket, WebSocketCloseStatus status, string reason)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
            return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await socket.CloseOutputAsync(status, TruncateReason(reason), cts.Token).ConfigureAwait(false); }
        catch { }
    }

    private static string TruncateReason(string reason)
    {
        if (string.IsNullOrEmpty(reason)) return string.Empty;
        const int max = 100; // RFC 6455 caps the close reason at 123 UTF-8 bytes.
        return reason.Length <= max ? reason : reason[..max];
    }

    private sealed class SessionState(int maxMessageBytes)
    {
        public int MaxMessageBytes { get; } = maxMessageBytes;
        public long ClientMessages, ClientBinaryMessages, ClientBytes;
        public long BackendMessages, BackendBinaryMessages, BackendBytes;
        public WebSocketCloseStatus? ClientCloseStatus, BackendCloseStatus;
        public string? CloseReason;
        public bool MessageTooLarge;
        private readonly object _closeLock = new();

        public void RecordMessage(bool fromClient, WebSocketMessageType type, long bytes)
        {
            if (fromClient)
            {
                Interlocked.Increment(ref ClientMessages);
                Interlocked.Add(ref ClientBytes, bytes);
                if (type == WebSocketMessageType.Binary)
                    Interlocked.Increment(ref ClientBinaryMessages);
            }
            else
            {
                Interlocked.Increment(ref BackendMessages);
                Interlocked.Add(ref BackendBytes, bytes);
                if (type == WebSocketMessageType.Binary)
                    Interlocked.Increment(ref BackendBinaryMessages);
            }
        }

        public void RecordClose(bool fromClient, WebSocketCloseStatus? status, string? description)
        {
            lock (_closeLock)
            {
                if (fromClient)
                    ClientCloseStatus ??= status;
                else
                    BackendCloseStatus ??= status;
                if (CloseReason is null && !string.IsNullOrWhiteSpace(description))
                    CloseReason = description.Length <= 200 ? description : description[..200];
            }
        }

        public RealtimeSessionStats ToStats(bool maxElapsed, bool idleElapsed, bool clientAborted) => new(
            Interlocked.Read(ref ClientMessages),
            Interlocked.Read(ref ClientBinaryMessages),
            Interlocked.Read(ref ClientBytes),
            Interlocked.Read(ref BackendMessages),
            Interlocked.Read(ref BackendBinaryMessages),
            Interlocked.Read(ref BackendBytes),
            ClientCloseStatus,
            BackendCloseStatus,
            CloseReason,
            maxElapsed,
            idleElapsed,
            MessageTooLarge,
            clientAborted);
    }
}
