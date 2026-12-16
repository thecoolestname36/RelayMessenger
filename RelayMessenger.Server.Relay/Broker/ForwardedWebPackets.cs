using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace RelayMessenger.Server.Relay.Broker;

/// <summary>
/// The packets web clients sent lately, so one sent again is not passed on again. A web client repeats a packet, byte for
/// byte, when the link died before our acknowledgment reached it, maybe long after the first copy went out; passing that
/// on would put an old packet on the radio.
/// <para>
/// Only an exact repeat (topic and bytes) counts, so no other packet can be mistaken for one. Bounded by count: the oldest
/// are forgotten first. In memory only, as the history is.
/// </para>
/// </summary>
public sealed class ForwardedWebPackets(int capacity = ForwardedWebPackets.DefaultCapacity)
{
    public const int DefaultCapacity = 20_000;

    private readonly object _gate = new();
    private readonly HashSet<UInt128> _known = new();
    private readonly Queue<UInt128> _order = new();

    /// <summary>Remembers the packet. False when it was already here: a repeat.</summary>
    public bool TryAdd(string topic, ReadOnlySequence<byte> payload)
    {
        var key = Fingerprint(topic, payload);
        lock (_gate)
        {
            if (!_known.Add(key)) return false;
            _order.Enqueue(key);
            if (_order.Count > capacity) _known.Remove(_order.Dequeue());
            return true;
        }
    }

    private static UInt128 Fingerprint(string topic, ReadOnlySequence<byte> payload)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(topic));
        hash.AppendData([0]); // no topic contains it
        foreach (var part in payload) hash.AppendData(part.Span);
        return BinaryPrimitives.ReadUInt128LittleEndian(hash.GetHashAndReset());
    }
}
