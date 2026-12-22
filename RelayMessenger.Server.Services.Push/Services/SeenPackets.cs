namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>Packets already read, so the copies other gateways upload do not alert again.</summary>
public sealed class SeenPackets(TimeProvider time)
{
    public const int Capacity = 10_000;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private readonly Lock _gate = new();
    private readonly HashSet<(uint From, uint Id)> _ids = [];
    private readonly Queue<((uint, uint) Packet, DateTimeOffset At)> _order = new();

    public bool Contains(uint from, uint id)
    {
        lock (_gate)
        {
            var oldest = time.GetUtcNow() - Window;
            while (_order.Count > 0 && _order.Peek().At <= oldest) _ids.Remove(_order.Dequeue().Packet);
            return _ids.Contains((from, id));
        }
    }

    public void Add(uint from, uint id)
    {
        lock (_gate)
        {
            if (!_ids.Add((from, id))) return;
            _order.Enqueue(((from, id), time.GetUtcNow()));
            while (_order.Count > Capacity) _ids.Remove(_order.Dequeue().Packet);
        }
    }
}
