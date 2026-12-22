using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class MapPinsTests
{
    private static readonly DateTime T0 = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    private static NodeStateModel Node(uint id, double lat, double lon, int minutesAgo, int bits = 0)
        => new() { Id = id, Latitude = lat, Longitude = lon, PrecisionBits = bits, Timestamp = T0.AddMinutes(-minutesAgo), LastSeen = T0.AddMinutes(-minutesAgo) };

    private static NodeService NewNodes() => new(NullLogger<NodeService>.Instance);

    // ---- one pin per node across the checked channels (E6) ----

    [Fact]
    public void ANodeHeardOnTwoCheckedChannels_GetsOnePin_AtItsNewestReport_CoarseOrPrecise()
    {
        var nodes = NewNodes();
        nodes.UpdateLocalNodeList(Node(1, 45.0, -93.0, minutesAgo: 30, bits: 32), "Alpha"); // precise, older
        nodes.UpdateLocalNodeList(Node(1, 45.5, -93.5, minutesAgo: 5, bits: 13), "Beta");   // coarse, newer

        var pin = Assert.Single(nodes.GetNodesOnChannels(["Alpha", "Beta"]));

        Assert.Equal("Beta", pin.Channel);
        Assert.Equal(45.5, pin.Node.Latitude);
        Assert.Equal(13, pin.Node.PrecisionBits);
    }

    [Fact]
    public void ANewerPreciseReport_BeatsAnOlderCoarseOne()
    {
        var nodes = NewNodes();
        nodes.UpdateLocalNodeList(Node(1, 45.5, -93.5, minutesAgo: 30, bits: 13), "Alpha");
        nodes.UpdateLocalNodeList(Node(1, 45.0, -93.0, minutesAgo: 5, bits: 32), "Beta");

        var pin = Assert.Single(nodes.GetNodesOnChannels(["Alpha", "Beta"]));

        Assert.Equal("Beta", pin.Channel);
        Assert.Equal(32, pin.Node.PrecisionBits);
    }

    [Fact]
    public void AnUncheckedChannel_DoesNotContribute_EvenWhenItsReportIsNewest()
    {
        var nodes = NewNodes();
        nodes.UpdateLocalNodeList(Node(1, 45.0, -93.0, minutesAgo: 30), "Alpha");
        nodes.UpdateLocalNodeList(Node(1, 46.0, -94.0, minutesAgo: 1), "Beta");
        nodes.UpdateLocalNodeList(Node(2, 47.0, -95.0, minutesAgo: 1), "Beta");

        var pins = nodes.GetNodesOnChannels(["Alpha"]);

        var pin = Assert.Single(pins);
        Assert.Equal((1u, "Alpha", 45.0), (pin.Node.Id, pin.Channel, pin.Node.Latitude));
        Assert.Empty(nodes.GetNodesOnChannels([]));
    }

    [Fact]
    public void ADirectMessagePosition_HasNoChannel_AndIsNeverOnTheMap()
    {
        var nodes = NewNodes();
        nodes.UpdateLocalNodeList(Node(1, 45.0, -93.0, minutesAgo: 1), channel: null);

        Assert.Empty(nodes.GetNodesOnChannels(["Alpha"]));
    }

    [Fact]
    public void Merge_TiesAreBrokenByReceiptThenChannelName_NotByOrder()
    {
        var a = new ChannelPosition(Node(1, 1, 1, 5), "B");
        var b = new ChannelPosition(Node(1, 2, 2, 5), "A");

        Assert.Equal("A", Assert.Single(MapNodeMerge.Newest([a, b])).Channel);
        Assert.Equal("A", Assert.Single(MapNodeMerge.Newest([b, a])).Channel);
    }

    [Fact]
    public void Merge_KeepsOnePinPerNode()
    {
        var pins = MapNodeMerge.Newest([
            new ChannelPosition(Node(1, 1, 1, 5), "A"), new ChannelPosition(Node(2, 2, 2, 5), "A"), new ChannelPosition(Node(1, 3, 3, 1), "B"),
        ]);

        Assert.Equal([1u, 2u], pins.Select(p => p.Node.Id).Order());
    }

    [Fact]
    public void ThePinCarriesTheKnownLongName()
    {
        var nodes = NewNodes();
        nodes.UpdateLocalNodeList(Node(1, 45, -93, 1), "Alpha");
        nodes.UpdateUser(new MeshUser(1, "Alice", "AL", null, "", T0));

        Assert.Equal("Alice", Assert.Single(nodes.GetNodesOnChannels(["Alpha"])).Node.Name);
    }

    // ---- our own pin (E5, E7) ----

    private static readonly MeshIdentity Me = MeshIdentity.FromPrivateKey(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray(), "Me Long", "ME");

    [Fact]
    public void OwnPin_ComesFromTheBrowsersFix_AtFullPrecision()
    {
        var pin = MapPins.Own(new OwnFix(45.123456789, -93.987654321, 250, T0), Me, null);

        Assert.NotNull(pin);
        Assert.Equal((Me.NodeNum, "ME", "Me Long"), (pin.Id, pin.ShortName, pin.LongName));
        Assert.Equal(45.123456789, pin.Latitude);
        Assert.Equal(-93.987654321, pin.Longitude);
        Assert.Equal(250, pin.Altitude);
    }

    [Fact]
    public void OwnPin_AgeCountsFromOurLastBroadcast_NoneBeforeTheFirst()
    {
        var fix = new OwnFix(45, -93, null, T0);
        var sent = T0.AddMinutes(-7);

        Assert.Equal(new DateTimeOffset(DateTime.SpecifyKind(sent, DateTimeKind.Utc)).ToUnixTimeMilliseconds(), MapPins.Own(fix, Me, sent)!.BroadcastMs);
        Assert.Equal(0, MapPins.Own(fix, Me, null)!.BroadcastMs);
    }

    [Fact]
    public void OwnPin_IsShownOnlyWhileThereIsAFix()
    {
        var own = new OwnLocation();
        Assert.Null(MapPins.Own(own.Current, Me, null));

        own.Set(new OwnFix(45, -93, null, T0));
        Assert.NotNull(MapPins.Own(own.Current, Me, null));

        own.Clear(); // location turned off in the app or blocked by the browser
        Assert.Null(MapPins.Own(own.Current, Me, null));
    }

    [Fact]
    public void OwnPin_NeedsAnIdentity_AndIgnoresAZeroFix()
    {
        Assert.Null(MapPins.Own(new OwnFix(45, -93, null, T0), null, null));
        Assert.Null(MapPins.Own(new OwnFix(0, 0, null, T0), Me, null));
    }

    [Fact]
    public void OtherPins_LeaveOutOurOwnNode_SoAPreviouslySentRoundedPositionNeverShows()
    {
        var reports = new[]
        {
            new ChannelPosition(Node(Me.NodeNum, 45.1, -93.1, 1, bits: 13), "Alpha"), // what we broadcast, rounded
            new ChannelPosition(Node(7, 46, -94, 1), "Alpha"),
            new ChannelPosition(Node(8, 0, 0, 1), "Alpha"),
        };

        Assert.Equal([7u], MapPins.Others(reports, Me.NodeNum).Select(r => r.Node.Id));
        Assert.Equal(2, MapPins.Others(reports, null).Count); // no identity yet: nothing to leave out
    }

    // ---- the marker the map gets (E10, E12) ----

    [Fact]
    public void Marker_CarriesTheChannel_ThePositionTime_AndTheNewestOfLastHeardAndLastSeen()
    {
        var node = Node(5, 45, -93, minutesAgo: 20);
        var heard = T0.AddMinutes(-2);

        var m = MapMarker.From(node, "FIVE", canMessage: true, channel: "Alpha", lastHeard: heard);

        Assert.Equal("Alpha", m.Channel);
        Assert.Equal(new DateTimeOffset(node.Timestamp).ToUnixTimeMilliseconds(), m.PositionMs);
        Assert.Equal(new DateTimeOffset(heard).ToUnixTimeMilliseconds(), m.LastHeardMs);
        Assert.True(m.CanMessage);

        var olderHeard = MapMarker.From(node, lastHeard: T0.AddHours(-3));
        Assert.Equal(new DateTimeOffset(node.LastSeen).ToUnixTimeMilliseconds(), olderHeard.LastHeardMs);
    }

    [Fact]
    public void Marker_WithoutAChannelOrTime_OmitsThem()
    {
        var m = MapMarker.From(new NodeStateModel { Id = 8, Latitude = 1, Longitude = 1 });

        Assert.Null(m.Channel);
        Assert.Equal(0, m.PositionMs);
    }

    // ---- waypoint channel (W1, W4) ----

    [Fact]
    public void NewWaypoint_PreselectsTheBroadcastChannel_ElseTheFirst()
    {
        Assert.Equal("Beta", WaypointChannels.DefaultFor(["Alpha", "Beta", "Gamma"], 1));
        Assert.Equal("Alpha", WaypointChannels.DefaultFor(["Alpha", "Beta", "Gamma"], null));
        Assert.Equal("Alpha", WaypointChannels.DefaultFor(["Alpha", "Beta"], 5)); // a stale index counts as none
        Assert.Null(WaypointChannels.DefaultFor([], null));
    }

    [Fact]
    public void WaypointDropdown_NewOneShowsThePickOrTheDefault_AnExistingOneIsLockedToItsChannel()
    {
        Assert.Equal("Gamma", WaypointChannels.Shown(isNew: true, picked: "Gamma", stored: null, fallback: "Alpha"));
        Assert.Equal("Alpha", WaypointChannels.Shown(isNew: true, picked: null, stored: null, fallback: "Alpha"));
        Assert.Equal("Beta", WaypointChannels.Shown(isNew: false, picked: "Gamma", stored: "Beta", fallback: "Alpha"));
        Assert.Null(WaypointChannels.Shown(isNew: false, picked: "Gamma", stored: null, fallback: "Alpha"));
    }

    // ---- our own pin with location off: the place we shared in a DM ----

    [Fact]
    public void WithNoFix_OurPinIsThePlaceWeSharedInADm_AndSaysSo()
    {
        var shared = new NodeStateModel { Id = Me.NodeNum, Latitude = 45.05, Longitude = -93.02, PrecisionBits = 13, LastSeen = T0, Timestamp = T0.AddSeconds(-3) };

        var pin = MapPins.OwnShared(shared, Me);

        Assert.NotNull(pin);
        Assert.Equal((Me.NodeNum, "ME", 45.05, -93.02), (pin.Id, pin.ShortName, pin.Latitude, pin.Longitude));
        Assert.Equal(PositionSourceText.SharedByYou, pin.Source);
        Assert.True(pin.PositionMs > 0); // a position with a time, like another node's: the popup shows its age, not "Last broadcast"
        Assert.Equal(0, pin.BroadcastMs);
        Assert.Null(pin.Altitude);
    }

    [Fact]
    public void WithNothingShared_OrNoIdentity_ThereIsNoSuchPin()
    {
        Assert.Null(MapPins.OwnShared(null, Me));
        Assert.Null(MapPins.OwnShared(new NodeStateModel { Id = 1, Latitude = 0, Longitude = 0 }, Me));
        Assert.Null(MapPins.OwnShared(new NodeStateModel { Id = 1, Latitude = 1, Longitude = 1 }, null));
    }

    [Fact]
    public void OurSharedPlace_CountsOnlyWhileItIsOurNewestReport_AChannelBroadcastNeverMakesAPin()
    {
        var nodes = NewNodes();
        var me = Me.NodeNum;
        nodes.UpdateLocalNodeList(Node(me, 45.0, -93.0, minutesAgo: 10), "Alpha"); // we broadcast on a channel
        Assert.Null(nodes.GetSharedPosition(me));                                    // location off: no pin (as before)

        nodes.UpdateDmPosition(Node(me, 45.1, -93.1, minutesAgo: 5));               // then shared a place in a DM
        Assert.Equal(45.1, nodes.GetSharedPosition(me)!.Latitude);
        Assert.NotNull(MapPins.OwnShared(nodes.GetSharedPosition(me), Me));

        nodes.UpdateLocalNodeList(Node(me, 45.2, -93.2, minutesAgo: 1), "Alpha");  // a later broadcast: the share is no longer the newest
        Assert.Null(nodes.GetSharedPosition(me));
    }

    [Fact]
    public void ShowOnMap_IsOfferedForOurOwnNode_WithAFixOrAPlaceWeShared()
    {
        Assert.NotNull(PositionSourceText.TargetFor(Me.NodeNum, isMe: true, hasOwn: true, pin: null));
        Assert.Null(PositionSourceText.TargetFor(Me.NodeNum, isMe: true, hasOwn: false, pin: null));
    }
}
