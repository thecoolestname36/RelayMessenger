namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>One connection to the relay, whatever runs on it.</summary>
internal interface IRelayLink
{
    string Module { get; }
    bool IsConnected { get; }
}

/// <summary>The relay connections that exist; <c>/health/ready</c> is ready while every one is up.</summary>
internal sealed class RelayConnectionRegistry
{
    private readonly List<IRelayLink> _connections = [];

    public void Add(IRelayLink connection)
    {
        lock (_connections) _connections.Add(connection);
    }

    public IReadOnlyList<(string Module, bool Connected)> Snapshot()
    {
        lock (_connections) return _connections.Select(c => (c.Module, c.IsConnected)).ToArray();
    }
}
