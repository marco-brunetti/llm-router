using System.Globalization;
using System.Text.RegularExpressions;

namespace LR.Core.Services;

/// <summary>
/// One established socket as reported by <c>ss -tin</c> (one line of addresses plus its TCP info).
/// For the NAS SFTP server this is the NAS→node transfer the model load actually performs.
/// </summary>
public sealed record SftpSocket(
    string LocalAddress,
    int LocalPort,
    string PeerAddress,
    int PeerPort,
    long BytesAcked,
    long BytesReceived,
    long BytesRetrans,
    double RttMs);

/// <summary>
/// Parsing/formatting helpers behind <c>ModelTransferLogService</c>. Kept free of I/O and EF so
/// the wire format of <c>ss</c> can be pinned by tests instead of being trusted from memory.
/// </summary>
public static partial class ModelTransferStats
{
    /// <summary>Decimal units: 1 MB = 1,000,000 bytes, matching the Mbps figures networks report.</summary>
    public static string HumanBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes >= 1_000_000_000L) return (bytes / 1_000_000_000d).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
        if (bytes >= 1_000_000L) return (bytes / 1_000_000d).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        if (bytes >= 1_000L) return (bytes / 1_000d).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
        return bytes.ToString(CultureInfo.InvariantCulture) + " B";
    }

    /// <summary>
    /// Maps a path as it exists on a Windows node (<c>N:\...</c>, <c>B:\...</c>, <c>S:\...</c>) to
    /// the NAS mount the router itself can stat. Returns null for node-local paths (C:\) and URLs.
    /// </summary>
    public static string? ToLocalNasPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal)) return null;

        if (trimmed.Length >= 2 && trimmed[1] == ':')
        {
            var root = char.ToUpperInvariant(trimmed[0]) switch
            {
                'N' => "/mnt/nasdata",
                'B' => "/mnt/BIG-HDD",
                'S' => "/mnt/SMALL-HDD",
                _ => null,
            };
            if (root is null) return null;

            var rest = trimmed[2..].TrimStart('\\', '/').Replace('\\', '/');
            return string.IsNullOrEmpty(rest) ? root : root + "/" + rest;
        }

        return trimmed.StartsWith('/') ? trimmed : null;
    }

    /// <summary>Parses <c>ss -tin</c> output into one record per established socket.</summary>
    public static IReadOnlyList<SftpSocket> ParseSsOutput(string? output)
    {
        var result = new List<SftpSocket>();
        if (string.IsNullOrWhiteSpace(output)) return result;

        (string local, int localPort, string peer, int peerPort)? pending = null;

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0) continue;

            var socket = SocketLineRegex().Match(line);
            if (socket.Success)
            {
                if (TrySplitEndpoint(socket.Groups[1].Value, out var local, out var localPort)
                    && TrySplitEndpoint(socket.Groups[2].Value, out var peer, out var peerPort))
                {
                    pending = (local, localPort, peer, peerPort);
                }
                continue;
            }

            if (pending is null) continue;

            // The TCP-info block follows the address line. Ignore any other continuation line
            // (newer ss versions can add more than one), and consume the block once counters appear.
            if (!line.Contains("bytes_acked:", StringComparison.Ordinal)) continue;

            result.Add(new SftpSocket(
                pending.Value.local,
                pending.Value.localPort,
                pending.Value.peer,
                pending.Value.peerPort,
                ParseLong(FieldRegex("bytes_acked", line)),
                ParseLong(FieldRegex("bytes_received", line)),
                ParseLong(FieldRegex("bytes_retrans", line)),
                ParseRtt(FieldRegex("rtt", line))));
            pending = null;
        }

        return result;
    }

    private static bool TrySplitEndpoint(string endpoint, out string address, out int port)
    {
        address = string.Empty;
        port = 0;

        // IPv6 endpoints are printed as [addr]:port; plain endpoints as addr:port.
        if (endpoint.StartsWith('['))
        {
            var close = endpoint.LastIndexOf(']');
            if (close <= 0 || close + 1 >= endpoint.Length || endpoint[close + 1] != ':') return false;
            address = endpoint[1..close];
            return int.TryParse(endpoint[(close + 2)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port);
        }

        var colon = endpoint.LastIndexOf(':');
        if (colon <= 0 || colon == endpoint.Length - 1) return false;
        address = endpoint[..colon];
        return int.TryParse(endpoint[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out port);
    }

    /// <summary>Reads the numeric value of one <c>name:value</c> field from a TCP-info line.</summary>
    private static string FieldRegex(string field, string line)
    {
        var match = Regex.Match(line, @"\b" + Regex.Escape(field) + @":(?<value>[\d.]+)", RegexOptions.CultureInvariant);
        return match.Success ? match.Groups["value"].Value : string.Empty;
    }

    private static long ParseLong(string value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;

    private static double ParseRtt(string value)
    {
        // "rtt:2.652/1.752" — the first number is the smoothed RTT.
        var slash = value.IndexOf('/');
        var smoothed = slash >= 0 ? value[..slash] : value;
        return double.TryParse(smoothed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
    }

    [GeneratedRegex(@"^\s*\d+\s+\d+\s+(\S+)\s+(\S+)\s*$")]
    private static partial Regex SocketLineRegex();
}
