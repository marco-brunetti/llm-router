using System.Threading.Channels;

namespace LR.Agent;

/// <summary>Queues validated direct LAN takeover requests for AgentWorker to process.</summary>
public sealed class AgentDirectBridge
{
    private readonly Channel<string> _requests = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });

    public void Enqueue(string handoffCode) => _requests.Writer.TryWrite(handoffCode);

    public IAsyncEnumerable<string> ReadAllAsync(CancellationToken ct) =>
        _requests.Reader.ReadAllAsync(ct);
}
