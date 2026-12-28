using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using LR.Core.Agents;

namespace LR.Agent;

/// <summary>
/// Tiny LAN HTTP listener for direct takeover requests used when the node's current main is
/// unreachable. Requires the per-agent DirectToken from agent.json; a valid request only enqueues
/// a handoff code for AgentWorker, which still has to pass the receiving router's claim flow.
/// </summary>
public sealed class AgentDirectListener : BackgroundService
{
    private const int MaxRequestBytes = 32 * 1024;
    private readonly AgentConfig _config;
    private readonly AgentDirectBridge _bridge;
    private readonly ILogger<AgentDirectListener> _logger;

    public AgentDirectListener(AgentConfig config, AgentDirectBridge bridge, ILogger<AgentDirectListener> logger)
    {
        _config = config;
        _bridge = bridge;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_config.DirectPort <= 0 || string.IsNullOrWhiteSpace(_config.DirectToken))
        {
            _logger.LogInformation("Direct takeover listener is disabled.");
            return;
        }

        TcpListener listener;
        try
        {
            listener = new TcpListener(IPAddress.Any, _config.DirectPort);
            listener.Start();
            _logger.LogInformation("Direct takeover listener on port {Port}.", _config.DirectPort);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not start direct takeover listener on port {Port}; continuing without it.", _config.DirectPort);
            return;
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException ex)
                {
                    _logger.LogDebug(ex, "Direct listener accept failed.");
                    continue;
                }
                _ = Task.Run(() => HandleClientAsync(client, stoppingToken), CancellationToken.None);
            }
        }
        finally
        {
            try { listener.Stop(); } catch { }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken stoppingToken)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var ct = timeout.Token;
            try
            {
                using var stream = client.GetStream();
                var buffer = new byte[MaxRequestBytes];
                int total = 0, headerEnd = -1;
                while (total < buffer.Length && headerEnd < 0)
                {
                    int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
                    if (n <= 0) return;
                    total += n;
                    headerEnd = FindHeaderEnd(buffer, total);
                }
                if (headerEnd < 0)
                {
                    await WriteResponseAsync(stream, 400, "Bad Request", "{\"success\":false,\"message\":\"Bad request.\"}", ct);
                    return;
                }

                var headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
                var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return;
                var requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (requestLine.Length < 2 || !requestLine[0].Equals("POST", StringComparison.OrdinalIgnoreCase)
                    || !requestLine[1].Equals(AgentProtocol.DirectHandoffPath, StringComparison.OrdinalIgnoreCase))
                {
                    await WriteResponseAsync(stream, 404, "Not Found", "{\"success\":false,\"message\":\"Not found.\"}", ct);
                    return;
                }

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1))
                {
                    int colon = line.IndexOf(':');
                    if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                }
                var presented = headers.TryGetValue(AgentProtocol.DirectTokenHeader, out var token) ? token : string.Empty;
                if (!TokensMatch(presented, _config.DirectToken!))
                {
                    await WriteResponseAsync(stream, 401, "Unauthorized", "{\"success\":false,\"message\":\"Invalid direct token.\"}", ct);
                    return;
                }
                if (!headers.TryGetValue("Content-Length", out var lengthText) || !int.TryParse(lengthText, out var length)
                    || length < 0 || length > 8192)
                {
                    await WriteResponseAsync(stream, 400, "Bad Request", "{\"success\":false,\"message\":\"Invalid content length.\"}", ct);
                    return;
                }
                int bodyStart = headerEnd + 4;
                while (total < bodyStart + length)
                {
                    int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
                    if (n <= 0) return;
                    total += n;
                }
                var body = Encoding.UTF8.GetString(buffer, bodyStart, length);
                AgentDirectHandoffRequest? request;
                try { request = JsonSerializer.Deserialize<AgentDirectHandoffRequest>(body, AgentProtocol.JsonOptions); }
                catch (JsonException) { request = null; }
                if (request is null || string.IsNullOrWhiteSpace(request.HandoffCode)
                    || AgentHandoffCodec.TryDecode(request.HandoffCode) is null)
                {
                    await WriteResponseAsync(stream, 400, "Bad Request", "{\"success\":false,\"message\":\"Invalid handoff code.\"}", ct);
                    return;
                }

                _bridge.Enqueue(request.HandoffCode.Trim());
                _logger.LogInformation("Accepted direct takeover request.");
                await WriteResponseAsync(stream, 202, "Accepted", "{\"success\":true,\"message\":\"Direct handoff request accepted.\"}", ct);
            }
            catch (OperationCanceledException) { /* timeout/stopping */ }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                _logger.LogDebug(ex, "Direct listener client connection ended.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Direct listener request failed.");
            }
        }
    }

    private static bool TokensMatch(string presented, string expected)
    {
        if (string.IsNullOrEmpty(presented) || string.IsNullOrEmpty(expected)) return false;
        var a = Encoding.UTF8.GetBytes(presented);
        var b = Encoding.UTF8.GetBytes(expected);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static int FindHeaderEnd(byte[] buffer, int length)
    {
        for (int i = 0; i + 3 < length; i++)
        {
            if (buffer[i] == (byte)'\r' && buffer[i + 1] == (byte)'\n'
                && buffer[i + 2] == (byte)'\r' && buffer[i + 3] == (byte)'\n')
                return i;
        }
        return -1;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int status, string reason, string json, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        try
        {
            await stream.WriteAsync(head, ct);
            await stream.WriteAsync(body, ct);
            await stream.FlushAsync(ct);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
    }
}
