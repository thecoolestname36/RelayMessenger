using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Positions that came in a DM: a source of their own in <see cref="NodeService"/> (docs/location-share-plan.md).</summary>
public class NodeDmPositionTests
{
    private sealed class MemoryStorage : IStorageInterop
    {
        public readonly Dictionary<string, string> Items = new();
        public Task<string?> GetItemAsync(string key) => Task.FromResult(Items.TryGetValue(key, out var v) ? v : null);
        public Task SetItemAsync(string key, string value) { Items[key] = value; return Task.CompletedTask; }
    }

    private static readonly DateTime T0 = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static DateTime At(int s) => T0.AddSeconds(s);
    private static NodeService New(MemoryStorage? storage = null)
    {
        var s = new NodeService(NullLogger<NodeService>.Instance, storage);
        s.RelayNow = () => At(1000);
        return s;
    }
    private static NodeStateModel Pos(uint id, double lat, double lon, DateTime t) => new() { Id = id, Latitude = lat, Longitude = lon, LastSeen = t, Timestamp = t, Region = "US", GatewayId = "!gw" };

    [Fact]
    public void ADmPosition_IsOnTheMap_WithNoChannelChecked()
    {
        var svc = New();
        svc.UpdateDmPosition(Pos(10, 45, -93, At(1)), At(1));
        var r = Assert.Single(svc.GetNodesOnChannels([]));
        Assert.True(r.InDm);
        Assert.Null(r.Channel);
        Assert.Equal(45, r.Node.Latitude);
    }

    [Fact]
    public void ANullChannelUpdate_StillIsNotADmPosition()
    {
        var svc = New();
        svc.UpdateLocalNodeList(Pos(10, 45, -93, At(1)), null, At(1));
        Assert.Empty(svc.GetNodesOnChannels([]));
    }

    [Fact]
    public void TheNewestReportWins_BetweenADmAndAChannel()
    {
        var svc = New();
        svc.UpdateLocalNodeList(Pos(10, 45, -93, At(1)), "Ch", At(1));
        svc.UpdateDmPosition(Pos(10, 46, -94, At(2)), At(2));
        Assert.True(Assert.Single(svc.GetNodesOnChannels(["Ch"])).InDm);

        svc.UpdateLocalNodeList(Pos(10, 47, -95, At(3)), "Ch", At(3));
        var r = Assert.Single(svc.GetNodesOnChannels(["Ch"]));
        Assert.Equal("Ch", r.Channel);
        Assert.Equal(47, r.Node.Latitude);
    }

    [Fact]
    public void AnOlderDmPosition_DoesNotReplaceANewerOne()
    {
        var svc = New();
        svc.UpdateDmPosition(Pos(10, 46, -94, At(5)), At(5));
        svc.UpdateDmPosition(Pos(10, 40, -90, At(2)), At(2));
        Assert.Equal(46, svc.GetNodesOnChannels([]).Single().Node.Latitude);
    }

    [Fact]
    public void AZeroZeroDmPosition_NeverGetsIn()
    {
        var svc = New();
        svc.UpdateDmPosition(Pos(10, 0, 0, At(1)), At(1));
        Assert.Empty(svc.GetNodesOnChannels([]));
        Assert.Empty(svc.GetNodes());
    }

    [Fact]
    public void PositionSource_SaysDmOrChannel_ByTheNewestReport()
    {
        var svc = New();
        svc.UpdateLocalNodeList(Pos(10, 45, -93, At(1)), "Ch", At(1));
        Assert.Equal("Ch", svc.GetPositionSource(10)!.Value.Channel);
        Assert.Equal("Ch", svc.GetPinSource(10, ["Ch"])!.Value.Channel);

        svc.UpdateDmPosition(Pos(10, 46, -94, At(2)), At(2));
        Assert.True(svc.GetPositionSource(10)!.Value.InDm);
        Assert.True(svc.GetPositionSources()[10].InDm);
        Assert.True(svc.GetPinSource(10, ["Ch"])!.Value.InDm);
        Assert.True(svc.GetPinSource(10, [])!.Value.InDm); // a DM shows whatever is checked
        Assert.Equal("Ch", svc.GetPositionChannel(10)); // the channel-only answers keep their meaning

        svc.UpdateLocalNodeList(Pos(10, 47, -95, At(3)), "Ch", At(3));
        Assert.Equal("Ch", svc.GetPositionSource(10)!.Value.Channel);
        Assert.Null(svc.GetPositionSource(99));
        Assert.Null(svc.GetPinSource(99, ["Ch"]));
    }

    [Fact]
    public async Task ADmPosition_SurvivesASaveAndReload()
    {
        var storage = new MemoryStorage();
        var a = New(storage);
        a.UpdateDmPosition(Pos(10, 45.5, -93.25, At(6)), At(6));
        await a.SaveNowAsync();

        var b = New(storage);
        await b.LoadAsync();
        var r = Assert.Single(b.GetNodesOnChannels([]));
        Assert.True(r.InDm);
        Assert.Equal(45.5, r.Node.Latitude);
        Assert.Empty(b.GetNodesOnChannel("Ch")); // not a channel position
    }

    [Fact]
    public async Task AV36Database_WithoutDmPositions_Loads()
    {
        var storage = new MemoryStorage();
        storage.Items["node_db"] = "{\"version\":1,\"nodes\":[{\"num\":10,\"positions\":[{\"channel\":\"Ch\",\"lat\":45,\"lon\":-93,\"seenMs\":1000,\"timeMs\":1000},{\"lat\":45,\"lon\":-93,\"seenMs\":1000,\"timeMs\":1000}]}],\"waypoints\":[]}";
        var b = New(storage);
        await b.LoadAsync();
        var r = Assert.Single(b.GetNodesOnChannels(["Ch"]));
        Assert.Equal("Ch", r.Channel);
        Assert.Empty(b.GetNodesOnChannels([]));
    }

    [Fact]
    public void RemovingTheNode_TakesItsDmPosition_AndReplayedHistoryDoesNotBringItBack()
    {
        var svc = New();
        svc.UpdateDmPosition(Pos(10, 45, -93, At(1)), At(1));
        svc.RemoveNode(10);
        Assert.Empty(svc.GetNodesOnChannels([]));
        svc.UpdateDmPosition(Pos(10, 45, -93, At(2)), At(2)); // replayed: the relay saw it before the removal
        Assert.Empty(svc.GetNodesOnChannels([]));
    }

    [Fact]
    public void ARenumberedNode_TakesItsOldNumbersDmPositionWithIt()
    {
        const uint oldNum = 0x1234_5678;
        var key = Enumerable.Repeat((byte)7, 32).ToArray();
        var svc = New();
        svc.UpdateUser(new MeshUser(oldNum, "R", "R", key, "X", At(5), "Client"), At(5));
        svc.UpdateDmPosition(Pos(oldNum, 45, -93, At(6)), At(6));
        svc.UpdateUser(new MeshUser(MeshNodeNumber.FromPublicKey(key), "R", "R", key, "X", At(50), "Client"), At(50));
        Assert.Empty(svc.GetNodesOnChannels([]));
        svc.UpdateDmPosition(Pos(oldNum, 45, -93, At(9)), At(9));
        Assert.Empty(svc.GetNodesOnChannels([]));
    }
}
