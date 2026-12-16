namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>The module relay connections that exist; <c>/health/ready</c> is ready while every one is up.</summary>
internal sealed class RelayConnectionRegistry
{
    private readonly List<RelayConnection> _connections = [];

    public void Add(RelayConnection connection)
    {
        lock (_connections) _connections.Add(connection);
    }

    public IReadOnlyList<(string Module, bool Connected)> Snapshot()
    {
        lock (_connections) return _connections.Select(c => (c.Module, c.IsConnected)).ToArray();
    }

    public bool AllConnected => Snapshot().All(c => c.Connected);
}
