namespace RelayMessenger.Server.RelayBroker.Broker;

/// <summary>
/// The relay's clock, in whole Unix milliseconds: the unit clients see in <c>relay-time-ms</c> and the CONNACK
/// <c>server-time-ms</c>. <see cref="Next"/> is strictly increasing, so no two stamps share a millisecond: clients compare
/// with strict before/after on these values, and a shared millisecond would let a history hole skip a packet.
/// </summary>
public sealed class RelayClock(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private long _lastMs;

    /// <summary>The time now, Unix ms. Not unique: use <see cref="Next"/> to stamp.</summary>
    public long NowMs => _time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>The next stamp: the time now, or one more than the last stamp when the clock has not moved on (or went back).</summary>
    public long Next()
    {
        var ms = NowMs;
        long last, next;
        do
        {
            last = Interlocked.Read(ref _lastMs);
            next = Math.Max(ms, last + 1);
        } while (Interlocked.CompareExchange(ref _lastMs, next, last) != last);
        return next;
    }
}
