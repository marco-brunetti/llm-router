using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;

using LR.Application.Pages.Api;
using LR.Core.Models;
using LR.Core.Services;
using LR.Providers.LlamaCpp;

namespace LR.Core.Tests.Providers;

public class RealtimeGatewayTests
{
    // ---- capability / validation helpers ----

    private static ModelPreset Preset(params (string Key, string Value)[] settings) => new()
    {
        Name = "voice",
        ModelPath = "omni.gguf",
        EngineSettings = settings.ToDictionary(s => s.Key, s => s.Value),
    };

    private static ServerInstance Server(ServerEngine engine = ServerEngine.LlamaCpp) => new() { Name = "voice-4070", Engine = engine };

    [Fact]
    public void RealtimeCapability_LlamaCppAudioModel_IsSupported()
    {
        Assert.True(RealtimeCapability.CanServe(Preset(), Server(), new LlamaServerProps { Audio = true }));
    }

    [Fact]
    public void RealtimeCapability_LlamaCppTextModel_IsNotSupported()
    {
        Assert.False(RealtimeCapability.CanServe(Preset(), Server(), new LlamaServerProps { Audio = false }));
        Assert.False(RealtimeCapability.CanServe(Preset(), Server(), props: null));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void RealtimeCapability_ExplicitSetting_WinsOverProps(string value, bool expected)
    {
        var preset = Preset((RealtimeCapability.PresetSetting, value));

        Assert.Equal(expected, RealtimeCapability.CanServe(preset, Server(), new LlamaServerProps { Audio = !expected }));
        Assert.Equal(expected, RealtimeCapability.CanServe(preset, Server(), props: null));
    }

    [Fact]
    public void RealtimeCapability_OtherEngines_AreRejectedEvenWhenOptedIn()
    {
        var preset = Preset((RealtimeCapability.PresetSetting, "true"));

        Assert.False(RealtimeCapability.CanServe(preset, Server(ServerEngine.AudioCpp), new LlamaServerProps { Audio = true }));
        Assert.False(RealtimeCapability.CanServe(preset, owner: null, new LlamaServerProps { Audio = true }));
    }

    [Theory]
    [InlineData("voice", null, "voice")]
    [InlineData(" voice ", "header", "voice")]
    [InlineData(null, "header-model", "header-model")]
    [InlineData("  ", "  ", null)]
    [InlineData(null, null, null)]
    public void ResolveModelName_PrefersQueryThenHeader(string? query, string? header, string? expected)
    {
        Assert.Equal(expected, RealtimeGateway.ResolveModelName(query, header));
    }

    [Fact]
    public void BuildBackendQuery_RewritesModel_AndStripsGatewayCredentials()
    {
        var query = new List<KeyValuePair<string, string?>>
        {
            new("model", "client-alias"),
            new("intent", "transcription"),
            new("api_key", "secret"),
            new("access_token", "secret"),
            new("flag", null),
        };

        var result = RealtimeGateway.BuildBackendQuery(query, "voice/realtime");

        Assert.Equal("?model=voice%2Frealtime&intent=transcription&flag", result);
        Assert.DoesNotContain("client-alias", result);
        Assert.DoesNotContain("secret", result);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("realtime", 1)]
    [InlineData("openai-beta.realtime-v1, realtime,realtime", 2)]
    public void ParseSubProtocols_SplitsAndDeduplicates(string header, int count)
    {
        Assert.Equal(count, RealtimeGateway.ParseSubProtocols(header).Count);
    }

    [Theory]
    [InlineData(null, "192.168.50.1", true)] // native client, no Origin
    [InlineData("http://192.168.50.1:5053", "192.168.50.1", true)] // same host
    [InlineData("http://localhost:3000", "192.168.50.1", true)] // loopback origin
    [InlineData("http://127.0.0.1:5173", "192.168.50.1", true)]
    [InlineData("http://[::1]:5173", "192.168.50.1", true)]
    [InlineData("https://evil.example", "192.168.50.1", false)] // cross-origin
    [InlineData("http://192.168.50.99:3000", "192.168.50.1", false)]
    [InlineData("null", "192.168.50.1", false)]
    [InlineData("not a url", "192.168.50.1", false)]
    public void IsOriginAllowed_AllowsSameHostAndLoopback_RejectsCrossOrigin(string? origin, string host, bool expected)
    {
        Assert.Equal(expected, RealtimeGateway.IsOriginAllowed(origin, host));
    }

    [Fact]
    public void IsOriginAllowed_HonorsExplicitAllowList()
    {
        Assert.True(RealtimeGateway.IsOriginAllowed("https://voice.example", "192.168.50.1", ["https://voice.example"]));
        Assert.False(RealtimeGateway.IsOriginAllowed("https://other.example", "192.168.50.1", ["https://voice.example"]));
    }

    // ---- backend WebSocket URL ----

    [Theory]
    [InlineData("http://127.0.0.1:8098", "?model=voice", "ws://127.0.0.1:8098/v1/realtime?model=voice")]
    [InlineData("http://192.168.50.2:8098", "model=voice&intent=transcription", "ws://192.168.50.2:8098/v1/realtime?model=voice&intent=transcription")]
    [InlineData("https://node.example:9443", "", "wss://node.example:9443/v1/realtime")]
    [InlineData("http://[::1]:8098", null, "ws://[::1]:8098/v1/realtime")]
    public void BuildRealtimeWebSocketUri_ConvertsSchemeHostPortAndQuery(string serverUrl, string? query, string expected)
    {
        Assert.Equal(expected, LlamaCppProvider.BuildRealtimeWebSocketUri(serverUrl, query).ToString());
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://host:21")]
    public void BuildRealtimeWebSocketUri_RejectsBadServerUrl(string serverUrl)
    {
        Assert.Throws<ArgumentException>(() => LlamaCppProvider.BuildRealtimeWebSocketUri(serverUrl, null));
    }

    // ---- bidirectional pump ----

    [Fact]
    public async Task PumpForwardsTextBinaryAndFragments_AndCountsMetadataOnly()
    {
        using var client = new FakeWebSocket();
        using var backend = new FakeWebSocket();
        var pumpTask = RealtimeProxy.PumpAsync(client, backend, new RealtimeProxyOptions(), CancellationToken.None);

        client.Enqueue(WebSocketMessageType.Text, "hello-from-client");
        await WaitUntilAsync(() => backend.SentTexts.Count == 1, "client frame not forwarded");
        Assert.Equal("hello-from-client", backend.SentTexts[0]);

        backend.Enqueue(WebSocketMessageType.Text, "hello-from-backend");
        backend.Enqueue(WebSocketMessageType.Binary, new byte[] { 1, 2 }, endOfMessage: false);
        backend.Enqueue(WebSocketMessageType.Binary, new byte[] { 3, 4 }, endOfMessage: true);
        await WaitUntilAsync(() => client.SentFrames.Count == 3, "backend frames not forwarded");

        Assert.Equal("hello-from-backend", client.SentTexts[0]);
        var binary = client.SentFrames.Where(f => f.Type == WebSocketMessageType.Binary).ToList();
        Assert.Equal(2, binary.Count);
        Assert.False(binary[0].EndOfMessage);
        Assert.True(binary[1].EndOfMessage);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, binary.SelectMany(f => f.Data).ToArray());

        // Fragmented client binary message in the other direction.
        backend.ClearSent();
        client.Enqueue(WebSocketMessageType.Binary, new byte[] { 7, 8 }, endOfMessage: false);
        client.Enqueue(WebSocketMessageType.Binary, new byte[] { 9 }, endOfMessage: false);
        client.Enqueue(WebSocketMessageType.Binary, new byte[] { 10 }, endOfMessage: true);
        await WaitUntilAsync(() => backend.SentFrames.Count == 3, "client fragments not forwarded");

        client.EnqueueClose(WebSocketCloseStatus.NormalClosure, "done");
        var stats = await pumpTask;

        Assert.Equal(WebSocketCloseStatus.NormalClosure, stats.ClientCloseStatus);
        Assert.Equal(2, stats.ClientToBackendMessages); // text + binary message
        Assert.Equal(1, stats.ClientToBackendBinaryMessages);
        Assert.Equal("hello-from-client".Length + 4, stats.ClientToBackendBytes);
        Assert.Equal(2, stats.BackendToClientMessages); // text + binary message
        Assert.Equal(1, stats.BackendToClientBinaryMessages);
        Assert.Equal("hello-from-backend".Length + 4, stats.BackendToClientBytes);
        Assert.Contains(backend.CloseOutputs, c => c.Status == WebSocketCloseStatus.NormalClosure);
    }

    [Fact]
    public async Task PumpEnforcesIdleTimeout()
    {
        using var client = new FakeWebSocket();
        using var backend = new FakeWebSocket();

        var stats = await RealtimeProxy.PumpAsync(client, backend,
            new RealtimeProxyOptions { IdleTimeout = TimeSpan.FromMilliseconds(150) }, CancellationToken.None);

        Assert.True(stats.IdleTimeoutExceeded);
        Assert.False(stats.MaxDurationExceeded);
        Assert.False(stats.ClientAborted);
        Assert.Contains(client.CloseOutputs, c => c.Reason == "idle timeout");
        Assert.Contains(backend.CloseOutputs, c => c.Reason == "idle timeout");
    }

    [Fact]
    public async Task PumpEnforcesMaximumSessionDuration()
    {
        using var client = new FakeWebSocket();
        using var backend = new FakeWebSocket();

        var stats = await RealtimeProxy.PumpAsync(client, backend,
            new RealtimeProxyOptions { MaxDuration = TimeSpan.FromMilliseconds(150), IdleTimeout = TimeSpan.FromSeconds(30) },
            CancellationToken.None);

        Assert.True(stats.MaxDurationExceeded);
        Assert.False(stats.IdleTimeoutExceeded);
        Assert.Contains(client.CloseOutputs, c => c.Reason == "session time limit");
    }

    [Fact]
    public async Task PumpRejectsOversizedMessage()
    {
        using var client = new FakeWebSocket();
        using var backend = new FakeWebSocket();

        client.Enqueue(WebSocketMessageType.Binary, new byte[16]);
        var stats = await RealtimeProxy.PumpAsync(client, backend,
            new RealtimeProxyOptions { IdleTimeout = TimeSpan.FromSeconds(5), MaxMessageBytes = 8 }, CancellationToken.None);

        Assert.True(stats.MessageTooLarge);
        Assert.Contains(client.CloseOutputs, c => c.Status == WebSocketCloseStatus.MessageTooBig);
        Assert.Contains(backend.CloseOutputs, c => c.Status == WebSocketCloseStatus.MessageTooBig);
    }

    [Fact]
    public async Task PumpMarksExternalCancellationAsClientAborted()
    {
        using var client = new FakeWebSocket();
        using var backend = new FakeWebSocket();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var stats = await RealtimeProxy.PumpAsync(client, backend, new RealtimeProxyOptions(), cts.Token);

        Assert.True(stats.ClientAborted);
        Assert.False(stats.IdleTimeoutExceeded);
        Assert.False(stats.MaxDurationExceeded);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string failure)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                Assert.Fail(failure);
            await Task.Delay(10);
        }
    }

    // ---- minimal in-memory WebSocket for pump tests ----

    private sealed class FakeWebSocket : WebSocket
    {
        private readonly Channel<(WebSocketMessageType Type, byte[] Data, bool End)> _inbound =
            Channel.CreateUnbounded<(WebSocketMessageType, byte[], bool)>();
        private readonly ConcurrentQueue<SentFrame> _sent = new();
        private readonly List<(WebSocketCloseStatus Status, string Reason)> _closeOutputs = [];
        private readonly object _lock = new();
        private WebSocketState _state = WebSocketState.Open;
        private WebSocketCloseStatus? _closeStatus;
        private string? _closeDescription;

        public IReadOnlyList<SentFrame> SentFrames => _sent.ToArray();
        public IReadOnlyList<string> SentTexts => _sent.Where(f => f.Type == WebSocketMessageType.Text)
            .Select(f => System.Text.Encoding.UTF8.GetString(f.Data)).ToList();
        public IReadOnlyList<(WebSocketCloseStatus Status, string Reason)> CloseOutputs
        {
            get { lock (_lock) return _closeOutputs.ToList(); }
        }

        public override WebSocketState State => _state;
        public override WebSocketCloseStatus? CloseStatus => _closeStatus;
        public override string? CloseStatusDescription => _closeDescription;
        public override string? SubProtocol => null;

        public void Enqueue(WebSocketMessageType type, string text, bool endOfMessage = true) =>
            Enqueue(type, System.Text.Encoding.UTF8.GetBytes(text), endOfMessage);

        public void Enqueue(WebSocketMessageType type, byte[] data, bool endOfMessage = true)
        {
            if (type == WebSocketMessageType.Close)
            {
                _closeStatus = WebSocketCloseStatus.NormalClosure;
                _closeDescription = "";
            }
            _inbound.Writer.TryWrite((type, data, endOfMessage));
        }

        public void EnqueueClose(WebSocketCloseStatus status, string description)
        {
            _closeStatus = status;
            _closeDescription = description;
            _inbound.Writer.TryWrite((WebSocketMessageType.Close, [], true));
        }

        public void ClearSent()
        {
            while (_sent.TryDequeue(out _)) { }
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            ReceiveCoreAsync(buffer, cancellationToken);

        private async Task<WebSocketReceiveResult> ReceiveCoreAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var (type, data, end) = await _inbound.Reader.ReadAsync(cancellationToken);
            if (type == WebSocketMessageType.Close)
            {
                _state = WebSocketState.CloseReceived;
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, _closeStatus, _closeDescription);
            }
            var count = Math.Min(buffer.Count, data.Length);
            if (count > 0)
                Array.Copy(data, 0, buffer.Array!, buffer.Offset, count);
            return new WebSocketReceiveResult(count, type, end && count == data.Length);
        }

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            _sent.Enqueue(new SentFrame(messageType, buffer.ToArray(), endOfMessage));
            return ValueTask.CompletedTask;
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            _sent.Enqueue(new SentFrame(messageType, buffer.ToArray()!, endOfMessage));
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            lock (_lock) _closeOutputs.Add((closeStatus, statusDescription ?? ""));
            _closeStatus = closeStatus;
            _closeDescription = statusDescription;
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override void Abort()
        {
            _state = WebSocketState.Aborted;
            _inbound.Writer.TryComplete();
        }

        public override void Dispose()
        {
            _state = WebSocketState.Closed;
            _inbound.Writer.TryComplete();
        }
    }

    private sealed record SentFrame(WebSocketMessageType Type, byte[] Data, bool EndOfMessage);
}
