using RelayMessenger.Server.Services.Common.Relay;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>
/// What History knows about the relay's clock and its own link: <see cref="NowMs"/> (null before the first CONNACK) and
/// <see cref="AsOfMs"/> (the relay time up to which History is known to have received everything: the last packet's relay
/// time or the last answered ping, never going back). All times are relay time: what the relay said last (its CONNACK, or a packet,
/// see <see cref="PacketSeen"/>) plus the time that passed since, by the slower of this machine's clocks
/// (<see cref="Moment"/>). Behind the relay costs a client a page it has already; ahead of it, every client would skip what
/// arrives until the relay's clock gets there, and a new member would never be served it.
/// The epoch ("nothing older exists") belongs to whatever holds the packets: <c>IHistoryRepository.GetOrSetEpochAsync</c>.
/// </summary>
public sealed class HistoryRelayState(TimeProvider time)
{
    private readonly object _gate = new();
    private RelayConnected? _said; // the relay's clock, and when it said so
    private long _asOfMs;
    private long _stampMs; // the newest stamp seen
    private Moment? _stampAt; // and when
    private bool _countsOn; // the relay's clock was set back, and its stamps only count on until it is there again

    /// <summary>
    /// Taken off the relay time we work out ourselves: a client must never close a hole above a time History had not yet received,
    /// and a packet stamped before <see cref="AsOfMs"/> is filed after it, later than whoever heard it live knows it. So it covers
    /// the network's delay and a relay whose clock is put right by a few seconds.
    /// </summary>
    public const long AliveMarginMs = 5_000;

    /// <summary>The relay's clock now, less <see cref="AliveMarginMs"/> so that it is never ahead of the relay's own; null before the first CONNACK.</summary>
    public long? NowMs { get { lock (_gate) return RelayTimeLocked(Moment.Now(time)); } }

    public long AsOfMs { get { lock (_gate) return _asOfMs; } }

    /// <summary>
    /// The relay time after which somebody who shows up now is served a channel's history; null before the first CONNACK. What was sent before it
    /// may still be on its way (we stood still, and catch up), so it is the relay's clock and not what has arrived. Only while the relay's stamps
    /// count on, behind which its clock is, is it the newest of them: what comes next is hardly later.
    /// </summary>
    public long? JoinMs { get { lock (_gate) return RelayTimeLocked(Moment.Now(time)) is { } now ? _countsOn ? _asOfMs : Math.Max(now, _asOfMs) : null; } }

    /// <summary>A stamp at most this much later than the one before may only count on: several packets can come with each millisecond.</summary>
    private const long CountsOnWithinMs = 10;

    /// <summary>... when at least this much time passed between the two.</summary>
    private static readonly TimeSpan CountsOnAfter = TimeSpan.FromSeconds(1);

    /// <summary>A CONNACK: the relay's clock from here on.</summary>
    public void Connected(RelayConnected connected)
    {
        ArgumentNullException.ThrowIfNull(connected);
        lock (_gate)
        {
            _said = connected;
            _asOfMs = Math.Max(_asOfMs, connected.ServerTimeMs);
        }
    }

    /// <summary>
    /// A packet was handled: its relay time and, when it was stored, the time it was filed under (never earlier).
    /// <para>
    /// Its stamp is the relay's clock when it came to the relay, or one more than the stamp before while the clock is behind that: in a burst of more
    /// than one packet for each millisecond, or after the clock was set back. A stamp that is later than we thought it is puts us right, unless
    /// it only counts on, which says nothing of a later time. One that is earlier is a packet that took its time, and no sign of an earlier clock: only
    /// stamps that hardly move while time passes are.
    /// </para>
    /// </summary>
    public void PacketSeen(long relayTimeMs, long? filedMs = null)
    {
        lock (_gate)
        {
            _asOfMs = Math.Max(_asOfMs, filedMs ?? relayTimeMs);
            var now = Moment.Now(time);
            var isNext = relayTimeMs == _stampMs + 1;
            _countsOn = relayTimeMs <= _stampMs + CountsOnWithinMs && (_countsOn || _stampAt is { } last && last.Until(now, time) >= CountsOnAfter);
            (_stampMs, _stampAt) = (Math.Max(_stampMs, relayTimeMs), now);
            if (_countsOn || !isNext && relayTimeMs > RelayTimeLocked(now)) _said = new RelayConnected(relayTimeMs, now);
        }
    }

    /// <summary>The relay answered a ping sent at <paramref name="at"/>, on a quiet link (<see cref="IRelayPacketHandler.OnAliveAsync"/>).</summary>
    public void Alive(Moment at)
    {
        lock (_gate) _asOfMs = Math.Max(_asOfMs, RelayTimeLocked(at) ?? 0);
    }

    private long? RelayTimeLocked(Moment at)
        => _said is { } s ? s.ServerTimeMs + (long)s.At.Until(at, time).TotalMilliseconds - AliveMarginMs : null;
}
