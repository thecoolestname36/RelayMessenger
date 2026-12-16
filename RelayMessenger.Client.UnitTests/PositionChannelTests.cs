using Meshtastic.Protobufs;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Per-channel position sharing: precision maths (as Meshtastic firmware), caps, the one position channel, saved-data migration and what is sent where.</summary>
public class PositionChannelTests
{
    private const string Own = "AAECAwQFBgcICQoLDA0ODw=="; // 16 bytes
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly Mock<IMqttService> _mqtt = new();
    private string? _saved;

    private ChannelService NewChannels(string? stored = null)
    {
        _saved = stored;
        TestChannels.AlreadyParticipating(_storage);
        _storage.Setup(s => s.GetItemAsync("mesh_channels")).ReturnsAsync(() => _saved);
        _storage.Setup(s => s.SetItemAsync("mesh_channels", It.IsAny<string>())).Callback<string, string>((_, v) => _saved = v).Returns(Task.CompletedTask);
        return TestChannels.WithLongFast(_storage.Object);
    }

    [Fact]
    public async Task MoveAsync_Reorders_KeepsEachChannelsChoices_AndTheFirstIsPrimary()
    {
        var c = NewChannels();
        await c.SaveAsync(new List<ChannelConfig> { new("Alpha", "AQ==", 13, BroadcastPosition: true), new("Beta", Own, 12), new("Gamma", Own, 11) });

        await c.MoveAsync(2, 0); // Gamma becomes primary
        Assert.Equal(new[] { "Gamma", "Alpha", "Beta" }, c.Configs.Select(x => x.Name));
        Assert.Equal("Gamma", c.Primary?.Name);
        Assert.Equal("Alpha", c.BroadcastChannel?.Name); // the pin travels with its channel
        Assert.Equal(11, c.Configs[0].PositionPrecision);
        Assert.Contains("\"Gamma\"", _saved); // saved

        await c.MoveAsync(0, 2);
        Assert.Equal(new[] { "Alpha", "Beta", "Gamma" }, c.Configs.Select(x => x.Name));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 1)]
    [InlineData(1, 5)]
    public async Task MoveAsync_OutOfRangeOrSamePlace_DoesNothing(int from, int to)
    {
        var c = NewChannels();
        await c.SaveAsync(new List<ChannelConfig> { new("Alpha", "AQ=="), new("Beta", Own) });
        _storage.Invocations.Clear();

        await c.MoveAsync(from, to);

        Assert.Equal(new[] { "Alpha", "Beta" }, c.Configs.Select(x => x.Name));
        _storage.Verify(s => s.SetItemAsync("mesh_channels", It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(405000000, 13, 405012480)]
    [InlineData(-742500000, 13, -742653952)]
    [InlineData(405000000, 10, 404750336)]
    [InlineData(405000000, 19, 405000192)]
    [InlineData(405000000, 32, 405000000)]
    public void Truncate_KeepsTopBitsAndCentresTheCell_LikeFirmware(int value, int bits, int expected)
        => Assert.Equal(expected, PositionPrecision.Truncate(value, bits));

    [Fact]
    public void PositionData_SetsPrecisionBits_AndTruncates()
    {
        var p = Position.Parser.ParseFrom(MeshPacketCodec.PositionData(40.5, -74.25, null, null, 13).Payload);
        Assert.Equal(405012480, p.LatitudeI);
        Assert.Equal(-742653952, p.LongitudeI);
        Assert.Equal(13u, p.PrecisionBits);
        var full = Position.Parser.ParseFrom(MeshPacketCodec.PositionData(40.5, -74.25).Payload);
        Assert.Equal(405000000, full.LatitudeI);
        Assert.Equal(32u, full.PrecisionBits);
    }

    [Fact]
    public void Radius_MatchesAndroid()
    {
        Assert.Equal("±2.9 km", PositionPrecision.RadiusLabel(13));
        Assert.Equal("±730 m", PositionPrecision.RadiusLabel(15));
        Assert.Equal("", PositionPrecision.RadiusLabel(32));
    }

    [Theory]
    [InlineData("AQ==", 32, 15)]
    [InlineData("AQ==", 19, 15)]
    [InlineData("AQ==", 12, 12)]
    [InlineData("", 32, 15)]
    [InlineData(Own, 32, 32)]
    [InlineData(Own, 19, 19)]
    [InlineData(Own, 25, 19)]
    [InlineData(Own, 0, 13)]
    [InlineData(Own, 4, 10)]
    public void Normalize_AppliesTheKeyCap(string psk, int bits, int expected)
        => Assert.Equal(expected, PositionPrecision.Normalize(bits, psk));

    [Fact]
    public async Task OnlyOneChannelCarriesPosition()
    {
        var c = NewChannels();
        await c.SaveAsync([new("A", Own, 13, true), new("B", Own, 16, false)]);
        await c.SetBroadcastAsync(1);
        Assert.Equal(1, c.BroadcastIndex);
        Assert.False(c.Configs[0].BroadcastPosition);
        Assert.Equal(13, c.Configs[0].PositionPrecision); // each channel remembers its precision
        Assert.Equal(16, c.Configs[1].PositionPrecision);
        await c.SetBroadcastAsync(null);
        Assert.Null(c.BroadcastIndex);
        await c.SaveAsync([new("A", Own, 13, true), new("B", Own, 16, true)]); // a safety net keeps the first
        Assert.Equal(0, c.BroadcastIndex);
        Assert.False(c.Configs[1].BroadcastPosition);
    }

    [Fact]
    public async Task ChangingTheKey_ReappliesTheCap_AndSurvivesReload()
    {
        var c = NewChannels();
        await c.SaveAsync([new("A", Own, 32, true)]);
        Assert.Equal(32, c.Configs[0].PositionPrecision);
        await c.SaveAsync([c.Configs[0] with { Psk = "AQ==" }]);
        Assert.Equal(15, c.Configs[0].PositionPrecision);
        var again = NewChannels(_saved);
        await again.LoadAsync();
        Assert.Equal(15, again.Configs[0].PositionPrecision);
        Assert.True(again.Configs[0].BroadcastPosition);
    }

    [Fact]
    public async Task Join_AddsChannelsWithPositionOff_AndReplacingAKeyKeepsItsChoices()
    {
        var c = NewChannels();
        await c.SaveAsync([new("LongFast", "AQ==", 13, true), new("Ops", Own, 17, false)]);
        await c.JoinAsync([new ChannelConfig("New", Own, 19, true)]);
        Assert.False(c.Configs[2].BroadcastPosition);
        Assert.Equal(0, c.BroadcastIndex);
        await c.JoinAsync([new ChannelConfig("Ops", "AQ==")]);
        Assert.Equal(15, c.Configs[1].PositionPrecision); // key now public: capped
        Assert.False(c.Configs[1].BroadcastPosition);
    }

    private async Task<(MessageRouterService router, List<byte[]> sent, ChannelService channels)> RouterAsync(params ChannelConfig[] configs)
    {
        var channels = NewChannels();
        await channels.SaveAsync(configs);
        var storage = new Mock<IStorageInterop>();
        TestChannels.AlreadyParticipating(storage);
        var identity = new MeshIdentityService(storage.Object, NullLogger<MeshIdentityService>.Instance);
        _mqtt.SetupGet(m => m.Region).Returns("US");
        var sent = new List<string>();
        var payloads = new List<byte[]>();
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, byte[], CancellationToken>((t, p, _) => { sent.Add(t); payloads.Add(p); }).Returns(Task.CompletedTask);
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        var router = new MessageRouterService(_mqtt.Object, nodes, identity, channels, NullLogger<MessageRouterService>.Instance, new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero));
        _topics = sent;
        _nodes = nodes;
        _identity = identity;
        return (router, payloads, channels);
    }

    private List<string> _topics = [];
    private NodeService _nodes = null!;
    private MeshIdentityService _identity = null!;

    [Fact]
    public async Task SendPosition_GoesOnlyOnThePositionChannel_AtItsPrecision()
    {
        var (router, payloads, channels) = await RouterAsync(new ChannelConfig("LongFast", "AQ==", 13, false), new ChannelConfig("Ops", Own, 13, true));
        Assert.True(await router.SendPositionAsync(40.5, -74.25));
        await WaitAsync(() => payloads.Count == 2); // our NodeInfo on Ops, then the position
        Assert.All(_topics, t => Assert.StartsWith("msh/US/2/e/Ops/", t));
        var d = MeshPacketCodec.TryDecode(payloads[1], [MeshChannel.FromBase64("Ops", Own)])!;
        var p = Position.Parser.ParseFrom(d.Data!.Payload);
        Assert.Equal(13u, p.PrecisionBits);
        Assert.Equal(405012480, p.LatitudeI);
        Assert.Equal(13, _nodes.GetNodes().Single(n => n.Id == _identity.Current!.NodeNum).PrecisionBits);
    }

    [Fact]
    public async Task SendPosition_OnAPublicKey_CapsAStoredHigherValueOnTheWire()
    {
        var (router, payloads, channels) = await RouterAsync(new ChannelConfig("LongFast", "AQ==", 13, true));
        Assert.True(await router.SendPositionAsync(40.5, -74.25));
        await WaitAsync(() => payloads.Count == 2); // our NodeInfo, then the position
        var p = Position.Parser.ParseFrom(MeshPacketCodec.TryDecode(payloads[1], [MeshChannel.FromBase64("LongFast", "AQ==")])!.Data!.Payload);
        Assert.Equal(13u, p.PrecisionBits);
        Assert.Equal(15, PositionPrecision.OnWireBits(32, "AQ=="));
    }

    [Fact]
    public async Task SendPosition_WithNoPositionChannel_SendsNothing()
    {
        var (router, payloads, _) = await RouterAsync(new ChannelConfig("LongFast", "AQ==", 13, false));
        Assert.False(await router.SendPositionAsync(40.5, -74.25));
        await Task.Delay(100);
        Assert.Empty(payloads);
    }

    private static async Task WaitAsync(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++) await Task.Delay(20);
        Assert.True(done());
    }
}
