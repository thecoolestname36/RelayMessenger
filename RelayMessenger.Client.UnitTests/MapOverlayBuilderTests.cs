using RelayMessenger.Client.Services;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class MapOverlayBuilderTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    private static NodeStateModel Node(uint id, double lat, double lon, int bits = 0, int snr = 0, double ageHours = 0)
        => new() { Id = id, Latitude = lat, Longitude = lon, PrecisionBits = bits, Snr = snr, LastSeen = Now.AddHours(-ageHours) };

    private static MapOverlayPayload Build(MapOverlaySettings s, NodeStateModel[]? nodes = null, NodeLink[]? links = null, MeshWaypoint[]? wps = null)
        => MapOverlayBuilder.Build(s, nodes ?? [], links ?? [], wps ?? [], id => $"n{id}", Now);

    private static readonly MapOverlaySettings AllOff = new(false, false, false, false);

    [Fact]
    public void ADmPin_KeepsItsPrecisionCircle_WithNoChannelChecked()
    {
        var p = MapOverlayBuilder.Build(new MapOverlaySettings(), [Node(1, 45, -93, 14)], [], [], id => $"n{id}", Now, null, []);
        Assert.Single(p.Precision);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(0)]
    public void PrecisionRadius_FullOrUnset_IsNull(int bits) => Assert.Null(MapOverlayBuilder.PrecisionRadiusMeters(bits));

    [Fact]
    public void PrecisionRadius_MatchesMeshtasticWebFormula()
    {
        Assert.Equal(11_673, MapOverlayBuilder.PrecisionRadiusMeters(11)); // 0.5 * 2^21/1e7 deg * 111319.49 m
        Assert.True(MapOverlayBuilder.PrecisionRadiusMeters(16) < MapOverlayBuilder.PrecisionRadiusMeters(13));
    }

    [Fact]
    public void AllOff_ProducesNothing()
    {
        var p = Build(AllOff, [Node(1, 45, -93, 14, -3)], [new NodeLink(1, 2, 3, Now)], [new MeshWaypoint(1, 1, 45, -93, "w", "", 0, null, Now)]);

        Assert.Empty(p.Precision);
        Assert.Empty(p.Links);
        Assert.Empty(p.Waypoints);
        Assert.Empty(p.Heat);
    }

    [Fact]
    public void Precision_SkipsFullPrecision_DedupesSamePlace_AndOrdersLargestFirst()
    {
        var p = Build(AllOff with { PrecisionCircles = true }, [
            Node(1, 45, -93, 16), Node(2, 45, -93, 16), // same place and size, e.g. repeated by two gateways
            Node(3, 46, -94, 12),
            Node(4, 47, -95, 32), Node(5, 48, -96, 0),    // exact position: no circle
        ]);

        Assert.Equal(new uint[] { 3, 1 }, p.Precision.Select(c => c.NodeId));
        Assert.True(p.Precision[0].RadiusMeters > p.Precision[1].RadiusMeters);
    }

    [Fact]
    public void Links_NeedBothEndsPositioned_AndFreshReports()
    {
        var p = Build(AllOff with { NeighborLinks = true },
            [Node(1, 45, -93), Node(2, 46, -94), Node(3, 0, 0)],
            [new NodeLink(1, 2, 6f, Now), new NodeLink(1, 3, 2f, Now), new NodeLink(2, 9, 1f, Now), new NodeLink(2, 1, -4f, Now.AddHours(-30))]);

        var line = Assert.Single(p.Links);
        Assert.Equal((1u, 2u, "n1", "n2", 6.0), (line.FromId, line.ToId, line.FromName, line.ToName, line.Snr));
    }

    [Fact]
    public void Waypoints_EditableOnlyWhenUnlockedOrOurs()
    {
        var wps = new[]
        {
            new MeshWaypoint(1, 9, 45, -93, "Open", "", 0, null, Now),
            new MeshWaypoint(2, 5, 45, -93, "Mine", "", 0, null, Now, LockedTo: 5),
            new MeshWaypoint(3, 9, 45, -93, "Theirs", "", 0, null, Now, LockedTo: 9),
        };
        var p = MapOverlayBuilder.Build(AllOff with { Waypoints = true }, [], [], wps, id => $"n{id}", Now, myNodeNum: 5);

        Assert.Equal(new[] { true, true, false }, p.Waypoints.OrderBy(w => w.Id).Select(w => w.Editable));
        Assert.Equal(new[] { false, true, true }, p.Waypoints.OrderBy(w => w.Id).Select(w => w.Locked));
        Assert.Equal(new[] { "n9", "you", "n9" }, p.Waypoints.OrderBy(w => w.Id).Select(w => w.By));
        // Without an identity nothing is editable.
        Assert.All(Build(AllOff with { Waypoints = true }, wps: wps).Waypoints, w => Assert.False(w.Editable));
    }

    [Fact]
    public void Waypoints_DropExpired_AndUseIconCodePoint()
    {
        var p = Build(AllOff with { Waypoints = true }, wps: [
            new MeshWaypoint(1, 9, 45, -93, "Camp", "desc", 0x1F3D5, null, Now),
            new MeshWaypoint(2, 9, 45, -93, "Old", "", 0, Now.AddMinutes(-1), Now),
            new MeshWaypoint(3, 9, 45, -93, "Default", "", 0, Now.AddHours(1), Now),
        ]);

        Assert.Equal(new[] { "Camp", "Default" }, p.Waypoints.Select(w => w.Name));
        Assert.Equal("🏕", p.Waypoints[0].Icon);
        Assert.Equal("📍", p.Waypoints[1].Icon);
    }

    [Fact]
    public void Heatmap_Density_WeighsEveryFreshPositionedNodeEqually()
    {
        var p = Build(AllOff with { Heatmap = true }, [Node(1, 45, -93), Node(2, 46, -94, ageHours: 30), Node(3, 0, 0)]);

        var h = Assert.Single(p.Heat);
        Assert.Equal(1, h.Weight);
    }

    [Fact]
    public void Heatmap_Snr_NormalisesAndSkipsUnmeasured()
    {
        var p = Build(AllOff with { Heatmap = true, HeatmapMode = HeatmapMode.Snr },
            [Node(1, 45, -93, snr: 10), Node(2, 46, -94, snr: -20), Node(3, 47, -95, snr: 0)]);

        Assert.Equal(new[] { 1.0, 0.0 }, p.Heat.Select(x => x.Weight));
    }

    [Fact]
    public void NodeService_Links_AreReplacedPerReporter()
    {
        var nodes = new NodeService(Microsoft.Extensions.Logging.Abstractions.NullLogger<NodeService>.Instance);
        nodes.UpdateNeighbors(1, [new NodeLink(1, 2, 1, Now), new NodeLink(1, 3, 1, Now)]);
        nodes.UpdateNeighbors(1, [new NodeLink(1, 4, 1, Now)]);
        nodes.UpdateNeighbors(5, [new NodeLink(5, 4, 1, Now)]);

        Assert.Equal(new uint[] { 4, 4 }, nodes.GetLinks().Select(l => l.To));
    }

    // History can arrive newest first, so node state must not depend on arrival order.
    private static NodeService NewNodes() => new(Microsoft.Extensions.Logging.Abstractions.NullLogger<NodeService>.Instance);

    [Fact]
    public void NodeService_OlderNeighborReport_DoesNotReplaceNewer()
    {
        var nodes = NewNodes();
        nodes.UpdateNeighbors(1, [new NodeLink(1, 2, 5, Now)]);
        nodes.UpdateNeighbors(1, [new NodeLink(1, 3, 5, Now.AddHours(-2))]); // older, arrives later

        Assert.Equal(new uint[] { 2 }, nodes.GetLinks().Select(l => l.To));
    }

    [Fact]
    public void NodeService_LocalWaypointStamp_ReplacesItsVersion_ButNotANewerReport()
    {
        var nodes = NewNodes();
        Assert.Equal(DateTime.UnixEpoch, nodes.LocalWaypointStamp(5)); // new: any report from the mesh outranks it
        nodes.UpdateWaypoint(new MeshWaypoint(5, 9, 45, -93, "Theirs", "", 0, null, Now), Now);

        // Our edit lands just after the version we edited, whatever the browser clock says...
        var local = nodes.LocalWaypointStamp(5);
        Assert.Equal(Now.AddTicks(1), local);
        nodes.UpdateWaypoint(new MeshWaypoint(5, 1, 45, -93, "Ours", "", 0, null, local), Now);
        Assert.Equal("Ours", nodes.GetWaypoint(5)!.Name);

        // ...so a later edit from the mesh (relay time a second on) still wins.
        nodes.UpdateWaypoint(new MeshWaypoint(5, 9, 45, -93, "Latest", "", 0, null, Now.AddSeconds(1)), Now);
        Assert.Equal("Latest", nodes.GetWaypoint(5)!.Name);
    }

    [Fact]
    public void NodeService_KeepsTheFirstPublicKey_ButStillTakesNewerNames()
    {
        var nodes = NewNodes();
        var key = Enumerable.Repeat((byte)1, 32).ToArray();
        nodes.UpdateUser(new MeshUser(9, "First", "FST", key, "", Now));
        nodes.UpdateUser(new MeshUser(9, "Renamed", "REN", Enumerable.Repeat((byte)2, 32).ToArray(), "", Now.AddMinutes(1)));
        nodes.UpdateUser(new MeshUser(9, "Again", "AGN", null, "", Now.AddMinutes(2)));

        Assert.Equal(key, nodes.GetPublicKey(9));
        Assert.Equal("Again", nodes.GetUser(9)!.LongName);
    }

    [Fact]
    public void NodeService_OlderUserAnnouncement_DoesNotReplaceNewer()
    {
        var nodes = NewNodes();
        nodes.UpdateUser(new MeshUser(9, "New Name", "NEW", null, "", Now));
        nodes.UpdateUser(new MeshUser(9, "Old Name", "OLD", null, "", Now.AddHours(-3)));

        Assert.Equal("New Name", nodes.GetUser(9)!.LongName);
    }

    [Fact]
    public void NodeService_Waypoint_OlderCreateCannotResurrectNewerDeletion_NorOverwriteNewerEdit()
    {
        var nodes = NewNodes();
        var deleted = new MeshWaypoint(1, 5, 45, -93, "Gone", "", 0, Now.AddMinutes(-1), Now);        // newest: deleted
        var created = new MeshWaypoint(1, 5, 45, -93, "Gone", "", 0, Now.AddHours(5), Now.AddHours(-2)); // older create
        nodes.UpdateWaypoint(deleted, Now);
        nodes.UpdateWaypoint(created, Now);
        Assert.Empty(nodes.GetWaypoints(Now));

        var newer = new MeshWaypoint(2, 5, 45, -93, "Renamed", "", 0, null, Now);
        var older = new MeshWaypoint(2, 5, 45, -93, "Original", "", 0, null, Now.AddHours(-1));
        nodes.UpdateWaypoint(newer, Now);
        nodes.UpdateWaypoint(older, Now);
        Assert.Equal("Renamed", Assert.Single(nodes.GetWaypoints(Now)).Name);
    }
}
