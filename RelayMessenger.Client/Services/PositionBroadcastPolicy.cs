using RelayMessenger.Client.Interops;

namespace RelayMessenger.Client.Services;

/// <summary>
/// Position broadcast settings, modelled on Meshtastic <c>Config.PositionConfig</c>:
/// <c>position_broadcast_secs</c> (<see cref="IntervalMinutes"/>), <c>position_broadcast_smart_enabled</c>,
/// <c>broadcast_smart_minimum_distance</c> and <c>broadcast_smart_minimum_interval_secs</c>.
/// </summary>
/// <param name="IntervalMinutes">The longest we go without broadcasting a position.</param>
/// <param name="SmartEnabled">Also broadcast as soon as we have moved far enough (smart position).</param>
/// <param name="SmartMinDistanceMeters">Lateral distance travelled since the last send that triggers a smart send.</param>
/// <param name="SmartMinIntervalSeconds">Minimum time since the last send before a smart send is allowed.</param>
public sealed record PositionBroadcastSettings(
    int IntervalMinutes = PositionBroadcastSettings.DefaultIntervalMinutes,
    bool SmartEnabled = true,
    int SmartMinDistanceMeters = PositionBroadcastSettings.DefaultSmartMinDistanceMeters,
    int SmartMinIntervalSeconds = PositionBroadcastSettings.DefaultSmartMinIntervalSeconds)
{
    public const int DefaultIntervalMinutes = 5;
    public const int MinIntervalMinutes = 1;
    public const int MaxIntervalMinutes = 1440;

    public const int DefaultSmartMinDistanceMeters = 100;
    public const int MinSmartDistanceMeters = 10;
    public const int MaxSmartDistanceMeters = 10_000;

    public const int DefaultSmartMinIntervalSeconds = 30;
    public const int MinSmartIntervalSeconds = 5;
    public const int MaxSmartIntervalSeconds = 3600;

    public TimeSpan Interval => TimeSpan.FromMinutes(IntervalMinutes);
    public TimeSpan SmartMinInterval => TimeSpan.FromSeconds(SmartMinIntervalSeconds);

    /// <summary>Clamps every value into its allowed range.</summary>
    public PositionBroadcastSettings Normalize() => this with
    {
        IntervalMinutes = Math.Clamp(IntervalMinutes, MinIntervalMinutes, MaxIntervalMinutes),
        SmartMinDistanceMeters = Math.Clamp(SmartMinDistanceMeters, MinSmartDistanceMeters, MaxSmartDistanceMeters),
        SmartMinIntervalSeconds = Math.Clamp(SmartMinIntervalSeconds, MinSmartIntervalSeconds, MaxSmartIntervalSeconds),
    };
}

/// <summary>Why a position was (or would be) broadcast.</summary>
public enum PositionSendReason
{
    None,
    /// <summary>Nothing sent yet since sharing started.</summary>
    Initial,
    /// <summary>The broadcast interval elapsed.</summary>
    Interval,
    /// <summary>Smart position: moved at least the minimum distance after the minimum interval.</summary>
    Moved,
    /// <summary>The broadcast channel does not have our position as it is now shared: broadcasting moved there, or its precision changed.</summary>
    Changed,
}

/// <summary>
/// A position we broadcast on one channel: where we were, when, and at which precision. <see cref="Key"/> names the channel (and
/// our node, since another node's position says nothing about ours).
/// </summary>
public sealed record SentPosition(string Key, double Latitude, double Longitude, int Bits, DateTimeOffset At)
{
    public GeoPosition Fix => new(Latitude, Longitude, null, null);
}

/// <summary>
/// Pure decision logic for when to broadcast our position (same rules as Meshtastic smart position):
/// send when the interval has elapsed, or — with smart position on — when we have moved at least
/// <see cref="PositionBroadcastSettings.SmartMinDistanceMeters"/> since the last send and at least
/// <see cref="PositionBroadcastSettings.SmartMinInterval"/> has passed.
/// </summary>
public static class PositionBroadcastPolicy
{
    public static PositionSendReason Evaluate(
        GeoPosition? latest, GeoPosition? lastSent, DateTimeOffset? lastSentAt, DateTimeOffset now, PositionBroadcastSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (lastSent is null || lastSentAt is null) return PositionSendReason.Initial;

        var elapsed = now - lastSentAt.Value;
        if (elapsed < TimeSpan.Zero) return PositionSendReason.Interval; // the clock was set back: do not wait for it to catch up
        if (elapsed >= settings.Interval) return PositionSendReason.Interval;

        if (settings.SmartEnabled && latest is not null && elapsed >= settings.SmartMinInterval &&
            DistanceMeters(lastSent, latest) >= settings.SmartMinDistanceMeters)
        {
            return PositionSendReason.Moved;
        }

        return PositionSendReason.None;
    }

    /// <summary>The most often a changed channel or precision is broadcast, so trying out settings sends only the last one.</summary>
    public static readonly TimeSpan MaxChangeGap = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The decision for the broadcast channel <paramref name="key"/> at <paramref name="bits"/>: as above, counted from the last
    /// broadcast <b>there</b>. Without one, or when it went out at another precision, we send at once, but no sooner than the
    /// smart minimum interval (30 s at most) after the last broadcast on any channel. The same rules hold for a page that was just
    /// opened, reloaded or woken: the broadcasts are remembered across those.
    /// </summary>
    public static PositionSendReason Evaluate(
        GeoPosition? latest, string key, int bits, IReadOnlyCollection<SentPosition> sent, DateTimeOffset now, PositionBroadcastSettings settings)
    {
        var (here, last) = Find(key, sent);
        if (here is not null && here.Bits == bits) return Evaluate(latest, here.Fix, here.At, now, settings);
        if (last is null) return PositionSendReason.Initial;
        return now < last.At || now - last.At >= ChangeGap(settings) ? PositionSendReason.Changed : PositionSendReason.None;
    }

    /// <summary>When that decision could next change without a new fix.</summary>
    public static DateTimeOffset NextCheck(
        GeoPosition? latest, string key, int bits, IReadOnlyCollection<SentPosition> sent, DateTimeOffset now, PositionBroadcastSettings settings)
    {
        var (here, last) = Find(key, sent);
        if (here is not null && here.Bits == bits) return NextCheck(latest, here.Fix, here.At, now, settings);
        return last is null ? now : last.At + ChangeGap(settings);
    }

    private static TimeSpan ChangeGap(PositionBroadcastSettings s) => s.SmartMinInterval < MaxChangeGap ? s.SmartMinInterval : MaxChangeGap;

    private static (SentPosition? Here, SentPosition? Last) Find(string key, IReadOnlyCollection<SentPosition> sent)
        => (sent.FirstOrDefault(s => s.Key == key), sent.MaxBy(s => s.At));

    /// <summary>
    /// When the decision could next change without a new fix: the interval deadline, or earlier when we
    /// have already moved far enough and are only waiting out the smart minimum interval.
    /// </summary>
    public static DateTimeOffset NextCheck(
        GeoPosition? latest, GeoPosition? lastSent, DateTimeOffset? lastSentAt, DateTimeOffset now, PositionBroadcastSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (lastSent is null || lastSentAt is null) return now;

        var next = lastSentAt.Value + settings.Interval;
        if (settings.SmartEnabled && latest is not null && DistanceMeters(lastSent, latest) >= settings.SmartMinDistanceMeters)
        {
            var smart = lastSentAt.Value + settings.SmartMinInterval;
            if (smart < next) next = smart;
        }
        return next;
    }

    /// <summary>Great-circle (haversine) distance between two fixes, in metres.</summary>
    public static double DistanceMeters(GeoPosition a, GeoPosition b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        const double earthRadius = 6_371_000;
        static double Rad(double deg) => deg * Math.PI / 180;
        var dLat = Rad(b.Latitude - a.Latitude);
        var dLon = Rad(b.Longitude - a.Longitude);
        var h = Math.Pow(Math.Sin(dLat / 2), 2) +
                Math.Cos(Rad(a.Latitude)) * Math.Cos(Rad(b.Latitude)) * Math.Pow(Math.Sin(dLon / 2), 2);
        return 2 * earthRadius * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }
}
