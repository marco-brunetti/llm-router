using LR.Core.Models;

namespace LR.Core.Agents;

/// <summary>
/// Candidate hosts for the node's authenticated direct-takeover listener. The router may have
/// been connected before from a different interface (wired vs Wi-Fi), so the last remote address
/// can be stale; the reported hostname and, for a self-node, loopback are tried as fallbacks.
/// </summary>
public static class DirectTakeoverAddresses
{
    public static IReadOnlyList<string> Build(RemoteAgent agent, string? localMachineName)
    {
        var hosts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? candidate)
        {
            var value = candidate?.Trim();
            if (string.IsNullOrWhiteSpace(value) || !seen.Add(value))
                return;
            hosts.Add(value);
        }

        Add(agent.HostOverride);
        Add(agent.LastRemoteAddress);
        Add(agent.Hostname);

        if (!string.IsNullOrWhiteSpace(agent.Hostname)
            && !string.IsNullOrWhiteSpace(localMachineName)
            && string.Equals(agent.Hostname.Trim(), localMachineName.Trim(), StringComparison.OrdinalIgnoreCase))
            Add("127.0.0.1");

        return hosts;
    }
}
