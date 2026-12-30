using LR.Core.Agents;
using LR.Core.Models;

namespace LR.Core.Tests.Agents;

public class DirectTakeoverAddressesTests
{
    [Fact]
    public void PrefersHostOverrideThenLastAddressThenHostname()
    {
        var agent = new RemoteAgent
        {
            HostOverride = "node.override",
            LastRemoteAddress = "192.168.50.2",
            Hostname = "DESKTOP-NODE",
        };

        Assert.Equal(
            ["node.override", "192.168.50.2", "DESKTOP-NODE"],
            DirectTakeoverAddresses.Build(agent, "OTHER-MACHINE"));
    }

    [Fact]
    public void AddsLoopbackForASelfNodeAndDeduplicates()
    {
        var agent = new RemoteAgent
        {
            LastRemoteAddress = "192.168.50.2",
            Hostname = "DESKTOP-C2A7033",
        };

        Assert.Equal(
            ["192.168.50.2", "DESKTOP-C2A7033", "127.0.0.1"],
            DirectTakeoverAddresses.Build(agent, "desktop-c2a7033"));
    }

    [Fact]
    public void DoesNotAddLoopbackForARemoteNode()
    {
        var agent = new RemoteAgent
        {
            LastRemoteAddress = "192.168.100.110",
            Hostname = "DESKTOP-K80II9K",
        };

        Assert.Equal(
            ["192.168.100.110", "DESKTOP-K80II9K"],
            DirectTakeoverAddresses.Build(agent, "DESKTOP-C2A7033"));
    }

    [Fact]
    public void DeduplicatesRepeatedCandidatesIgnoringCase()
    {
        var agent = new RemoteAgent
        {
            HostOverride = "Node.LAN",
            LastRemoteAddress = "node.lan",
            Hostname = "NODE.LAN",
        };

        Assert.Equal(["Node.LAN"], DirectTakeoverAddresses.Build(agent, "OTHER"));
    }
}
