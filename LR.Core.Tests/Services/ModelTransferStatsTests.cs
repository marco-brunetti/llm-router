using LR.Core.Services;

namespace LR.Core.Tests.Services;

public class ModelTransferStatsTests
{
    // Trimmed from a real `ss -tin state established '( sport = :2222 )'` on the router.
    private const string SampleSsOutput =
        "Recv-Q Send-Q   Local Address:Port    Peer Address:Port\n" +
        "0      0         192.168.50.1:2222    192.168.50.2:50873\n" +
        "\tcubic wscale:8,10 rto:203 rtt:2.652/1.752 ato:40 mss:1460 pmtu:1500 rcvmss:1460 advmss:1460 cwnd:10 bytes_sent:167326 bytes_retrans:1136 bytes_acked:167326 bytes_received:103457 segs_out:5300 segs_in:2747\n" +
        "0      0      192.168.100.161:2222 192.168.100.110:49769\n" +
        "\tcubic wscale:8,10 rto:266 rtt:65.152/19.366 ato:40 mss:1460 pmtu:1500 rcvmss:1460 advmss:1460 cwnd:10 bytes_sent:5331512458 bytes_retrans:0 bytes_acked:5331511322 bytes_received:7447889 segs_out:3680650 segs_in:214688\n";

    [Fact]
    public void ParseSsOutput_ReadsAddressAndCountersPerSocket()
    {
        var sockets = ModelTransferStats.ParseSsOutput(SampleSsOutput);

        Assert.Equal(2, sockets.Count);

        var wired = sockets[0];
        Assert.Equal("192.168.50.1", wired.LocalAddress);
        Assert.Equal(2222, wired.LocalPort);
        Assert.Equal("192.168.50.2", wired.PeerAddress);
        Assert.Equal(50873, wired.PeerPort);
        Assert.Equal(167326, wired.BytesAcked);
        Assert.Equal(103457, wired.BytesReceived);
        Assert.Equal(1136, wired.BytesRetrans);
        Assert.Equal(2.652, wired.RttMs, 3);

        var wireless = sockets[1];
        Assert.Equal("192.168.100.161", wireless.LocalAddress);
        Assert.Equal("192.168.100.110", wireless.PeerAddress);
        Assert.Equal(5331511322, wireless.BytesAcked);
        Assert.Equal(0, wireless.BytesRetrans);
        Assert.Equal(65.152, wireless.RttMs, 3);
    }

    [Fact]
    public void ParseSsOutput_HandlesEmptyOutputAndIncompleteBlocks()
    {
        Assert.Empty(ModelTransferStats.ParseSsOutput(null));
        Assert.Empty(ModelTransferStats.ParseSsOutput(string.Empty));
        Assert.Empty(ModelTransferStats.ParseSsOutput(
            "0 0 192.168.50.1:2222 192.168.50.2:50873\n\tcubic rtt:1.0/1.0\n"));
    }

    [Fact]
    public void ParseSsOutput_SplitsBracketedIpv6Endpoints()
    {
        var sockets = ModelTransferStats.ParseSsOutput(
            "0 0 [::ffff:192.168.50.1]:2222 [::ffff:192.168.50.2]:5000\n" +
            "\tcubic rtt:1.5/0.5 bytes_acked:42 bytes_received:7 bytes_retrans:0\n");

        var socket = Assert.Single(sockets);
        Assert.Equal("::ffff:192.168.50.1", socket.LocalAddress);
        Assert.Equal(2222, socket.LocalPort);
        Assert.Equal("::ffff:192.168.50.2", socket.PeerAddress);
        Assert.Equal(42, socket.BytesAcked);
    }

    [Theory]
    [InlineData(@"N:\.llama\models\LFM\model.gguf", "/mnt/nasdata/.llama/models/LFM/model.gguf")]
    [InlineData("n:/models/x.gguf", "/mnt/nasdata/models/x.gguf")]
    [InlineData(@"B:\a.gguf", "/mnt/BIG-HDD/a.gguf")]
    [InlineData(@"S:\a.gguf", "/mnt/SMALL-HDD/a.gguf")]
    [InlineData("/mnt/nasdata/a.gguf", "/mnt/nasdata/a.gguf")]
    public void ToLocalNasPath_MapsNodePathsToNasMounts(string input, string expected) =>
        Assert.Equal(expected, ModelTransferStats.ToLocalNasPath(input));

    [Theory]
    [InlineData(@"C:\Users\Marco\model.gguf")]
    [InlineData(@"D:\model.gguf")]
    [InlineData("https://example.com/model.gguf")]
    [InlineData("")]
    [InlineData(null)]
    public void ToLocalNasPath_ReturnsNullForNonNasPaths(string? input) =>
        Assert.Null(ModelTransferStats.ToLocalNasPath(input));

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(999, "999 B")]
    [InlineData(1_500, "1.5 KB")]
    [InlineData(96_500_000, "96.5 MB")]
    [InlineData(5_322_223_200, "5.32 GB")]
    public void HumanBytes_UsesDecimalUnits(long bytes, string expected) =>
        Assert.Equal(expected, ModelTransferStats.HumanBytes(bytes));
}
