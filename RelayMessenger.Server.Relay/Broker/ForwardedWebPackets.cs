using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace RelayMessenger.Server.Relay.Broker;

/// <summary>
/// The packets of web clients the relay passed on lately, so one sent again is not passed on again. A web client repeats a packet,
/// byte for byte, when the link died before our acknowledgment reached it, maybe long after the first copy went out; passing that
/// on would put an old packet on the radio.
/// <para>
/// Only an exact repeat (topic and bytes) counts, so no other packet can be mistaken for one. Bounded by count: the oldest
/// are forgotten first. In memory only, as the history is.
/// </para>
/// <para>
/// Looking a packet up and remembering it are two steps, because Relay Services may have to be asked in between: one that is refused
/// is not remembered, so it can be sent again once its channel is approved.
/// </para>
/// </summary>
public sealed class ForwardedWebPackets(int capacity = ForwardedWebPackets.DefaultCapacity)
{
    public const int DefaultCapacity = 20_000;

    private readonly object _gate = new();
    private readonly HashSet<UInt128> _known = new();
    private readonly Queue<UInt128> _order = new();

    /// <summary>What a packet is known by.</summary>
    public static UInt128 Fingerprint(string topic, ReadOnlySequence<byte> payload)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(topic));
        hash.AppendData([0]); // no topic contains it
        foreach (var part in payload) hash.AppendData(part.Span);
        return BinaryPrimitives.ReadUInt128LittleEndian(hash.GetHashAndReset());
    }

    /// <summary>Whether the packet was passed on already: a repeat.</summary>
    public bool Contains(UInt128 packet)
    {
        lock (_gate) return _known.Contains(packet);
    }

    /// <summary>
    /// Remembers a packet that is about to be passed on. False when it is here already: a repeat, also when the other copy came in
    /// while this one waited for its answer. Only one of the two gets a true, and only that one may be passed on.
    /// </summary>
    public bool TryAdd(UInt128 packet)
    {
        lock (_gate)
        {
            if (!_known.Add(packet)) return false;
            _order.Enqueue(packet);
            if (_order.Count > capacity) _known.Remove(_order.Dequeue());
            return true;
        }
    }
}
