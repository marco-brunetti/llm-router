using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using LR.Core.Data;
using LR.Core.Interfaces;
using LR.Core.Models;
using LR.Core.Services;

namespace LR.Application.Services;

/// <summary>
/// Watches every server startup and writes down how fast the model actually crossed the network
/// from the NAS, and over which path. The measurement is taken on the NAS side, from the TCP
/// byte counters of the SFTP sockets (port 2222) that carry the node's <c>N:</c> mount, so it
/// reflects the real transfer rather than the total load time (which also includes VRAM
/// allocation and engine start-up).
///
/// Why this exists: a cold start can be fast from the dashboard and slow from a gateway request
/// while the router's start path is identical for both. When that happens, the difference is in
/// the transfer (mount host, Wi-Fi fallback, link stalls), and the only way to tell them apart
/// afterwards is to have recorded the rate and the peer address at the time.
///
/// Output:
/// <list type="bullet">
///   <item><c>data/model-transfer.log</c> — one start block per load, with a line every few
///   seconds and a summary (moved bytes, average/peak MB/s, local interface, peer, retransmits).</item>
///   <item>Two <c>ServerLogs</c> rows per load (start + result), visible in the server's log page;
///   the result row is a warning when the transfer was slow or moved no NAS traffic at all.</item>
///   <item>An information line in the router journal when a load finishes.</item>
/// </list>
/// </summary>
public sealed class ModelTransferLogService : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FileLineEvery = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan NoTrafficWarnAfter = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SessionHardLimit = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan InterfaceCacheLifetime = TimeSpan.FromSeconds(30);

    private const int SftpPort = 2222;
    private const long MaxLogBytes = 8L * 1024 * 1024;
    private const double SlowAverageBytesPerSecond = 20_000_000d;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ModelTransferLogService> _logger;
    private readonly string _logPath;
    private readonly Dictionary<Guid, Session> _sessions = new();

    private DateTime _interfacesLoadedUtc = DateTime.MinValue;
    private Dictionary<string, string> _interfaceByAddress = new(StringComparer.Ordinal);
    private bool _ssUnavailable;

    public ModelTransferLogService(IServiceScopeFactory scopeFactory, ILogger<ModelTransferLogService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _logPath = Path.Combine(AppContext.BaseDirectory, "data", "model-transfer.log");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunTickAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Model transfer monitor tick failed; continuing.");
            }

            try { await Task.Delay(Tick, stoppingToken); }
            catch (TaskCanceledException) { }
        }
    }

    private async Task RunTickAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<LRDbContext>();

        // One tiny read; also gives us the status the session needs to decide when to finish.
        var instances = await context.ServerInstances.AsNoTracking().ToListAsync(cancellationToken);

        // 1. Start watching every server that entered Starting (a start or a live swap).
        foreach (var instance in instances.Where(i => i.Status == ServerStatus.Starting))
        {
            if (_sessions.ContainsKey(instance.Id))
                continue;

            ModelPreset? preset = null;
            if (instance.ActivePresetId is { } presetId)
            {
                preset = await context.ModelPresets.AsNoTracking()
                    .FirstOrDefaultAsync(p => p.Id == presetId, cancellationToken);
            }

            var session = new Session
            {
                InstanceId = instance.Id,
                ServerName = instance.Name,
                PresetName = preset?.Name,
                ExpectedBytes = ExpectedBytes(preset),
                StartedUtc = DateTime.UtcNow,
                LastTrafficUtc = DateTime.UtcNow,
            };
            _sessions[instance.Id] = session;

            var expected = session.ExpectedBytes > 0
                ? $" expected={ModelTransferStats.HumanBytes(session.ExpectedBytes)}"
                : string.Empty;
            AppendLine(Line($"[{session.ServerName}] start preset={session.PresetName ?? "?"}{expected} path={SafePath(preset?.ModelPath)}"));

            AddServerLog(context, session.InstanceId, ServerLogLevel.Info,
                $"Model transfer monitor: watching startup of '{session.PresetName ?? "active preset"}'" +
                (session.ExpectedBytes > 0 ? $" ({ModelTransferStats.HumanBytes(session.ExpectedBytes)} expected from the NAS)." : "."));
            await context.SaveChangesAsync(cancellationToken);
        }

        if (_sessions.Count == 0)
            return;

        // 2. Sample the NAS-side SFTP sockets and attribute the movement to each starting server.
        var sockets = ReadSftpSockets();
        var now = DateTime.UtcNow;
        foreach (var session in _sessions.Values)
            UpdateSession(session, sockets, now);

        // 3. Finish sessions whose server left Starting (or that outlived the hard limit).
        foreach (var session in _sessions.Values.ToList())
        {
            var instance = instances.FirstOrDefault(i => i.Id == session.InstanceId);
            var expired = now - session.StartedUtc > SessionHardLimit;
            if (instance is { Status: ServerStatus.Starting } && !expired)
                continue;

            _sessions.Remove(session.InstanceId);
            await FinishSessionAsync(context, session, instance?.Status, cancellationToken);
        }
    }

    /// <summary>
    /// Adds this tick's socket byte deltas to the session. A socket that disappears keeps the
    /// bytes already counted; a socket that appears (or whose counters reset) only contributes
    /// from the next tick, so tunnel reconnects cannot produce fake bursts.
    /// </summary>
    private void UpdateSession(Session session, IReadOnlyList<SftpSocket> sockets, DateTime now)
    {
        var elapsed = (now - session.LastSampleUtc).TotalSeconds;
        if (elapsed <= 0)
            elapsed = 1;

        long movedThisTick = 0;
        long retransThisTick = 0;
        var movedByLocal = new Dictionary<string, long>(StringComparer.Ordinal);
        var movedByPeer = new Dictionary<string, long>(StringComparer.Ordinal);
        double maxRtt = 0;

        foreach (var socket in sockets)
        {
            var key = $"{socket.LocalAddress}:{socket.LocalPort}>{socket.PeerAddress}:{socket.PeerPort}";
            if (!session.Sockets.TryGetValue(key, out var state))
            {
                session.Sockets[key] = new SocketState
                {
                    LocalAddress = socket.LocalAddress,
                    PeerAddress = socket.PeerAddress,
                    LastAcked = socket.BytesAcked,
                    LastRetrans = socket.BytesRetrans,
                };
                continue;
            }

            var delta = socket.BytesAcked - state.LastAcked;
            var retrans = socket.BytesRetrans - state.LastRetrans;
            state.LastAcked = socket.BytesAcked;
            state.LastRetrans = socket.BytesRetrans;

            // A shrinking counter means a new socket reused the endpoint; take it as a fresh baseline.
            if (delta < 0) continue;
            if (retrans > 0) retransThisTick += retrans;

            if (delta == 0) continue;

            movedThisTick += delta;
            state.MovedBytes += delta;

            movedByLocal[socket.LocalAddress] = movedByLocal.GetValueOrDefault(socket.LocalAddress) + delta;
            movedByPeer[socket.PeerAddress] = movedByPeer.GetValueOrDefault(socket.PeerAddress) + delta;
            if (socket.RttMs > maxRtt) maxRtt = socket.RttMs;
        }

        session.LastSampleUtc = now;
        session.MovedBytes += movedThisTick;
        session.RetransmittedBytes += retransThisTick;
        if (maxRtt > session.MaxRttMs) session.MaxRttMs = maxRtt;

        if (movedThisTick > 0)
        {
            session.LastTrafficUtc = now;

            var rate = movedThisTick / elapsed;
            if (rate > session.PeakBytesPerSecond) session.PeakBytesPerSecond = rate;

            var local = movedByLocal.MaxBy(kv => kv.Value).Key;
            var peer = movedByPeer.MaxBy(kv => kv.Value).Key;
            session.BytesByLocal[local] = session.BytesByLocal.GetValueOrDefault(local) + movedByLocal[local];
            session.BytesByPeer[peer] = session.BytesByPeer.GetValueOrDefault(peer) + movedByPeer[peer];
        }

        var sinceStart = (now - session.StartedUtc).TotalSeconds;

        if (sinceStart >= 1 && (now - session.LastLineUtc).TotalSeconds >= FileLineEvery.TotalSeconds)
        {
            session.LastLineUtc = now;
            var local = session.PrimaryLocal;
            var peer = session.PrimaryPeer;
            var path = local is null ? "no-traffic" : $"{local}({InterfaceNameFor(local)})->{peer}";
            var rtt = session.MaxRttMs > 0 ? $" rtt={session.MaxRttMs:0.0}ms" : string.Empty;
            var rateNow = movedThisTick / elapsed;
            AppendLine(Line(
                $"[{session.ServerName}] +{sinceStart:0}s {rateNow / 1_000_000d:0.0} MB/s" +
                $" moved={ModelTransferStats.HumanBytes(session.MovedBytes)} path={path}{rtt}"));
        }

        if (!session.WarnedNoTraffic
            && movedThisTick == 0
            && (now - session.LastTrafficUtc).TotalSeconds >= NoTrafficWarnAfter.TotalSeconds)
        {
            session.WarnedNoTraffic = true;
            AppendLine(Line(
                $"[{session.ServerName}] warning: no SFTP traffic for {(now - session.LastTrafficUtc).TotalSeconds:0}s " +
                $"while starting (model may be node-local or served from the node's cache)"));
        }
    }

    private async Task FinishSessionAsync(LRDbContext context, Session session, ServerStatus? status, CancellationToken cancellationToken)
    {
        var elapsed = (DateTime.UtcNow - session.StartedUtc).TotalSeconds;
        var avg = elapsed > 0 ? session.MovedBytes / elapsed : 0;
        var local = session.PrimaryLocal;
        var peer = session.PrimaryPeer;
        var path = local is null ? "none" : $"{local}({InterfaceNameFor(local)})->{peer}";

        var dataNote = session.MovedBytes == 0
            ? "no NAS traffic observed"
            : $"{ModelTransferStats.HumanBytes(session.MovedBytes)} moved, avg {avg / 1_000_000d:0.0} MB/s, peak {session.PeakBytesPerSecond / 1_000_000d:0.0} MB/s";
        var slow = session.MovedBytes > 0 && avg < SlowAverageBytesPerSecond && elapsed >= 30;

        AppendLine(Line(
            $"[{session.ServerName}] done elapsed={elapsed:0.0}s status={status?.ToString() ?? "gone"} " +
            $"{dataNote} path={path} rtt_max={session.MaxRttMs:0.0}ms retrans={ModelTransferStats.HumanBytes(session.RetransmittedBytes)}" +
            (slow ? " SLOW" : string.Empty)));

        _logger.LogInformation(
            "Model transfer for '{Server}' ({Preset}): {Elapsed:0.0}s, {Moved} @ avg {Avg:0.0} MB/s (peak {Peak:0.0} MB/s) via {Path}{Slow}",
            session.ServerName,
            session.PresetName ?? "?",
            elapsed,
            ModelTransferStats.HumanBytes(session.MovedBytes),
            avg / 1_000_000d,
            session.PeakBytesPerSecond / 1_000_000d,
            path,
            slow ? " — SLOW" : string.Empty);

        var level = slow || session.MovedBytes == 0 ? ServerLogLevel.Warning : ServerLogLevel.Info;
        var prefix = slow ? "SLOW model transfer: " : session.MovedBytes == 0 ? "Model transfer: " : "Model transfer: ";
        AddServerLog(context, session.InstanceId, level,
            $"{prefix}{dataNote} over {elapsed:0.0}s via {path}" +
            (session.RetransmittedBytes > 0 ? $" ({ModelTransferStats.HumanBytes(session.RetransmittedBytes)} retransmitted)" : string.Empty) + ".");
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Could not persist the model transfer log row.");
        }
    }

    private static void AddServerLog(LRDbContext context, Guid instanceId, ServerLogLevel level, string message)
    {
        context.Set<ServerLog>().Add(new ServerLog
        {
            ServerInstanceId = instanceId,
            Timestamp = DateTime.UtcNow,
            Level = ((int)level).ToString(CultureInfo.InvariantCulture),
            Message = message.Length > 4000 ? message[..4000] : message,
        });
    }

    private static long ExpectedBytes(ModelPreset? preset)
    {
        if (preset is null) return 0;

        long total = 0;
        foreach (var path in new[] { preset.ModelPath, preset.Mmproj, preset.SpecDraftModel })
        {
            var local = ModelTransferStats.ToLocalNasPath(path);
            if (local is null) continue;
            try
            {
                var info = new FileInfo(local);
                if (info.Exists) total += info.Length;
            }
            catch
            {
                // A missing/permission-denied file only makes the "expected" hint smaller.
            }
        }

        return total;
    }

    private IReadOnlyList<SftpSocket> ReadSftpSockets()
    {
        if (_ssUnavailable) return Array.Empty<SftpSocket>();

        try
        {
            var psi = new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"ss -tin state established '( sport = :{SftpPort} )'");

            using var process = Process.Start(psi);
            if (process is null) return Array.Empty<SftpSocket>();

            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(2000))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            }

            return ModelTransferStats.ParseSsOutput(output);
        }
        catch (Exception ex)
        {
            _ssUnavailable = true;
            _logger.LogWarning(ex, "Model transfer monitor could not run ss; transfer rates will not be logged until the next restart.");
            return Array.Empty<SftpSocket>();
        }
    }

    private void AppendLine(string line)
    {
        try
        {
            var directory = Path.GetDirectoryName(_logPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var file = new FileInfo(_logPath);
            if (file.Exists && file.Length > MaxLogBytes)
                File.Move(_logPath, _logPath + ".1", overwrite: true);

            File.AppendAllText(_logPath, line + Environment.NewLine);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not append to the model transfer log.");
        }
    }

    private static string Line(string message) =>
        DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) + " " + message;

    private string InterfaceNameFor(string? address)
    {
        if (address is null) return "?";
        if ((DateTime.UtcNow - _interfacesLoadedUtc) > InterfaceCacheLifetime)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                        map[unicast.Address.ToString()] = nic.Name;
                }
            }
            catch
            {
                // Interface names are a detail; the addresses still identify the path.
            }

            _interfaceByAddress = map;
            _interfacesLoadedUtc = DateTime.UtcNow;
        }

        return _interfaceByAddress.TryGetValue(address, out var name) ? name : "?";
    }

    private static string SafePath(string? path) => string.IsNullOrWhiteSpace(path) ? "?" : path.Trim();

    private sealed class Session
    {
        public required Guid InstanceId { get; init; }
        public required string ServerName { get; init; }
        public string? PresetName { get; init; }
        public long ExpectedBytes { get; init; }
        public DateTime StartedUtc { get; init; } = DateTime.UtcNow;
        public DateTime LastSampleUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastLineUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastTrafficUtc { get; set; } = DateTime.UtcNow;
        public bool WarnedNoTraffic { get; set; }
        public Dictionary<string, SocketState> Sockets { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> BytesByLocal { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> BytesByPeer { get; } = new(StringComparer.Ordinal);
        public long MovedBytes { get; set; }
        public long RetransmittedBytes { get; set; }
        public double PeakBytesPerSecond { get; set; }
        public double MaxRttMs { get; set; }

        public string? PrimaryLocal => BytesByLocal.Count == 0 ? null : BytesByLocal.MaxBy(kv => kv.Value).Key;
        public string? PrimaryPeer => BytesByPeer.Count == 0 ? null : BytesByPeer.MaxBy(kv => kv.Value).Key;
    }

    private sealed class SocketState
    {
        public required string LocalAddress { get; init; }
        public required string PeerAddress { get; init; }
        public long LastAcked { get; set; }
        public long LastRetrans { get; set; }
        public long MovedBytes { get; set; }
    }
}
