using System.Collections.Concurrent;
using RelayMessenger.Server.Services.Common.Relay;

namespace RelayMessenger.Server.Services.Common.UnitTests;

/// <summary>An <see cref="IRelayPacketHandler"/> that records what its connection delivered.</summary>
internal sealed class RecordingHandler(params string[] filters) : IRelayPacketHandler
{
    public IReadOnlyList<string> TopicFilters { get; } = filters;
    public ConcurrentQueue<RelayPacket> Packets { get; } = new();
    public ConcurrentQueue<RelayConnected> Connected { get; } = new();
    public ConcurrentQueue<Moment> Alive { get; } = new();

    /// <summary>Set to make the handler throw on the next packet.</summary>
    public bool ThrowOnPacket { get; set; }

    public int Concurrent { get; private set; }
    public int MaxConcurrent { get; private set; }

    public async Task OnPacketAsync(RelayPacket packet, CancellationToken ct)
    {
        Concurrent++;
        MaxConcurrent = Math.Max(MaxConcurrent, Concurrent);
        try
        {
            await Task.Delay(5, ct);
            if (ThrowOnPacket) { ThrowOnPacket = false; throw new InvalidOperationException("boom"); }
            Packets.Enqueue(packet);
        }
        finally { Concurrent--; }
    }

    /// <summary>Set to make every connection fail after its subscriptions.</summary>
    public bool ThrowOnConnected { get; init; }

    public Task OnConnectedAsync(RelayConnected connected, CancellationToken ct)
    {
        Connected.Enqueue(connected);
        return ThrowOnConnected ? throw new InvalidOperationException("boom") : Task.CompletedTask;
    }

    public Task OnAliveAsync(Moment at, CancellationToken ct) { Alive.Enqueue(at); return Task.CompletedTask; }
}
