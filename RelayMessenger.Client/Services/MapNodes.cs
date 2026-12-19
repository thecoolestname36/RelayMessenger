using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>
/// A node's position and where it came from: the channel it was reported on, or a direct message (<see cref="Channel"/> is
/// null, <see cref="InDm"/> true). A channel is never given a name to stand for "a DM": a user may name one anything.
/// </summary>
public sealed record ChannelPosition(NodeStateModel Node, string? Channel)
{
    /// <summary>The position came in a direct message, not on a channel.</summary>
    public bool InDm => Channel is null;
}

/// <summary>Where a node's newest position came from: a channel, or a DM (<see cref="Channel"/> null).</summary>
public readonly record struct PositionSource(string? Channel)
{
    public bool InDm => Channel is null;
}

/// <summary>Which position report the map draws for a node heard on several channels.</summary>
public static class MapNodeMerge
{
    /// <summary>
    /// One report per node: the newest, whether it is precise or coarse (the sender's time orders them). A tie goes to the
    /// later receipt, then to the channel name, so the result never depends on dictionary order.
    /// </summary>
    public static List<ChannelPosition> Newest(IEnumerable<ChannelPosition> reports)
    {
        ArgumentNullException.ThrowIfNull(reports);
        return reports
            .GroupBy(r => r.Node.Id)
            .Select(g => g
                .OrderByDescending(r => r.Node.Timestamp)
                .ThenByDescending(r => r.Node.LastSeen)
                .ThenBy(r => r.Channel, StringComparer.Ordinal)
                .First())
            .ToList();
    }
}

/// <summary>Which pins the main map draws besides the merged reports.</summary>
public static class MapPins
{
    /// <summary>
    /// Our own pin: the browser's current fix at full precision, taken from <see cref="OwnLocation"/> only (never from what we
    /// sent, which is rounded). No fix (location off in the app, or not allowed by the browser) or no identity: no pin. The
    /// channel checkboxes do not come into it. Its age line counts from <paramref name="lastBroadcastUtc"/>, our last
    /// scheduled or smart broadcast (<see cref="LocationSharingService.LastSentUtc"/>; replies to requests do not count),
    /// and is hidden while there is none this visit.
    /// </summary>
    public static MapMarker? Own(OwnFix? fix, MeshIdentity? me, DateTime? lastBroadcastUtc)
    {
        if (fix is null || me is null) return null;
        if (fix.Latitude == 0 && fix.Longitude == 0) return null;
        static long Ms(DateTime t) => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        return new MapMarker(me.NodeNum, me.ShortName, me.LongName, fix.Latitude, fix.Longitude, fix.Altitude,
            Ms(fix.ReceivedUtc), BroadcastMs: lastBroadcastUtc is { } sent ? Ms(sent) : 0);
    }

    /// <summary>The other nodes' pins: reports with a position, without our own node (its pin is <see cref="Own"/>).</summary>
    public static List<ChannelPosition> Others(IEnumerable<ChannelPosition> reports, uint? myNodeNum)
        => reports.Where(r => r.Node.Id != myNodeNum && !(r.Node.Latitude == 0 && r.Node.Longitude == 0)).ToList();
}
