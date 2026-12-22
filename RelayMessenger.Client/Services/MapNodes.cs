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

/// <summary>
/// The one order of a node's position reports, for the map, the node cards and the node's page alike: the newest by the
/// sender's time; a tie goes to the later receipt, then to a DM before a channel, then to the channel name. Nothing here
/// depends on arrival or dictionary order, so two places that ask never name different reports.
/// </summary>
public static class PositionOrder
{
    /// <summary>Below zero when report <paramref name="a"/> (from <paramref name="channelA"/>, null = a DM) is shown before <paramref name="b"/>.</summary>
    public static int Compare(NodeStateModel a, string? channelA, NodeStateModel b, string? channelB)
    {
        var byTime = b.Timestamp.CompareTo(a.Timestamp);
        if (byTime != 0) return byTime;
        var bySeen = b.LastSeen.CompareTo(a.LastSeen);
        return bySeen != 0 ? bySeen : StringComparer.Ordinal.Compare(channelA, channelB); // null (a DM) sorts first
    }

    /// <summary>Whether <paramref name="a"/> is shown rather than <paramref name="b"/>.</summary>
    public static bool Beats(NodeStateModel a, string? channelA, NodeStateModel b, string? channelB) => Compare(a, channelA, b, channelB) < 0;

    /// <summary>The same order over <see cref="ChannelPosition"/>s: the first is the one shown.</summary>
    public static IComparer<ChannelPosition> Reports { get; } = Comparer<ChannelPosition>.Create((x, y) => Compare(x.Node, x.Channel, y.Node, y.Channel));
}

/// <summary>Which position report the map draws for a node heard on several channels.</summary>
public static class MapNodeMerge
{
    /// <summary>One report per node: the first by <see cref="PositionOrder"/> (the newest, whether it is precise or coarse).</summary>
    public static List<ChannelPosition> Newest(IEnumerable<ChannelPosition> reports)
    {
        ArgumentNullException.ThrowIfNull(reports);
        return reports
            .GroupBy(r => r.Node.Id)
            .Select(g => g.Min(PositionOrder.Reports)!)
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

    /// <summary>
    /// Our own pin while the browser gives no fix (<see cref="Own"/> comes first): the place we last shared in a DM, when
    /// that is our node's newest report (<see cref="NodeService.GetSharedPosition"/>). It is what the other person got,
    /// rounded when it was shared approximate, and its popup says so. A position we broadcast on a channel never makes a
    /// pin: with location off that pin is gone.
    /// </summary>
    public static MapMarker? OwnShared(NodeStateModel? shared, MeshIdentity? me)
    {
        if (shared is null || me is null) return null;
        if (shared.Latitude == 0 && shared.Longitude == 0) return null;
        static long Ms(DateTime t) => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        return new MapMarker(me.NodeNum, me.ShortName, me.LongName, shared.Latitude, shared.Longitude, shared.AltitudeMeters == 0 ? null : shared.AltitudeMeters,
            Ms(shared.LastSeen), PositionMs: Ms(shared.Timestamp), Source: PositionSourceText.SharedByYou);
    }

    /// <summary>The other nodes' pins: reports with a position, without our own node (its pin is <see cref="Own"/>).</summary>
    public static List<ChannelPosition> Others(IEnumerable<ChannelPosition> reports, uint? myNodeNum)
        => reports.Where(r => r.Node.Id != myNodeNum && !(r.Node.Latitude == 0 && r.Node.Longitude == 0)).ToList();
}
