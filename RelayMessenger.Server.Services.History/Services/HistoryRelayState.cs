using RelayMessenger.Server.Services.Common.Relay;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>
/// What History knows about the relay's clock and its own link: <see cref="RelayTimeAt"/> (null before the first CONNACK) and
/// <see cref="AsOfMs"/> (the relay time up to which History is known to have received everything: the last packet's relay
/// time or the last answered ping, never going back). All times are relay time: local time plus the offset the last CONNACK
/// gave. The epoch ("nothing older exists") belongs to whatever holds the packets: <c>IHistoryRepository.GetOrSetEpochAsync</c>.
/// </summary>
public sealed class HistoryRelayState
{
    private readonly object _gate = new();
    private long _offsetMs;
    private bool _haveOffset;
    private long _asOfMs;

    /// <summary>
    /// Taken off a ping's relay time: the clock offset comes from one CONNACK and ignores network latency, and a client must
    /// never close a hole above a time History had not yet received.
    /// </summary>
    public const long AliveMarginMs = 2_000;

    /// <summary>
    /// The relay's clock at local time <paramref name="at"/>, less <see cref="AliveMarginMs"/> so that it is never ahead of the
    /// relay's own; null before the first CONNACK.
    /// </summary>
    public long? RelayTimeAt(DateTimeOffset at)
    {
        lock (_gate) return _haveOffset ? at.ToUnixTimeMilliseconds() + _offsetMs - AliveMarginMs : null;
    }

    public long AsOfMs { get { lock (_gate) return _asOfMs; } }

    /// <summary>A CONNACK: takes the clock offset.</summary>
    public void Connected(RelayConnected connected)
    {
        ArgumentNullException.ThrowIfNull(connected);
        lock (_gate)
        {
            _offsetMs = connected.ServerTimeMs - connected.At.ToUnixTimeMilliseconds();
            _haveOffset = true;
            _asOfMs = Math.Max(_asOfMs, connected.ServerTimeMs);
        }
    }

    /// <summary>A packet's relay time was handled (stored or not).</summary>
    public void PacketSeen(long relayTimeMs)
    {
        lock (_gate) _asOfMs = Math.Max(_asOfMs, relayTimeMs);
    }

    /// <summary>The relay answered a ping sent at local time <paramref name="at"/>, on a quiet link (<see cref="IRelayPacketHandler.OnAliveAsync"/>).</summary>
    public void Alive(DateTimeOffset at)
    {
        lock (_gate)
        {
            if (_haveOffset) _asOfMs = Math.Max(_asOfMs, at.ToUnixTimeMilliseconds() + _offsetMs - AliveMarginMs);
        }
    }
}
