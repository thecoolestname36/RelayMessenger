using Google.Protobuf;
using Meshtastic.Protobufs;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The position settings an invite link carries: encoding, reading, joining and the wording around them.</summary>
public class ChannelInvitePositionTests
{
    private const string Own = "AAECAwQFBgcICQoLDA0ODw==";
    private const string OtherKey = "Dw4NDAsKCQgHBgUEAwIBAA==";
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly ChannelService _channels;

    public ChannelInvitePositionTests()
    {
        _storage.Setup(s => s.SetItemAsync("mesh_channels", It.IsAny<string>())).Returns(Task.CompletedTask);
        _channels = TestChannels.WithLongFast(_storage.Object);
    }

    private static string Payload(ChannelSet set) => Convert.ToBase64String(set.ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static ChannelSettings Settings(string name, string psk, uint? precision)
    {
        var s = new ChannelSettings { Name = name, Psk = ByteString.CopyFrom(Convert.FromBase64String(psk)) };
        if (precision is { } p) s.ModuleSettings = new ModuleSettings { PositionPrecision = p };
        return s;
    }

    private static ChannelConfig ParseOne(ChannelSet set)
    {
        Assert.True(ChannelLink.TryParse(Payload(set), out var channels, out var error), error);
        return Assert.Single(channels);
    }

    private static ChannelSet Decode(string payload)
    {
        var b = payload.Replace('-', '+').Replace('_', '/');
        b += (b.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
        return ChannelSet.Parser.ParseFrom(Convert.FromBase64String(b));
    }

    // ---- encoding ----

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Encode_CarriesThePrecisionWhenEitherSwitchIsOn(bool broadcast, bool requests)
    {
        var channel = new ChannelConfig("Ops", Own, 16, broadcast, requests, Number: 1, Mode: DeliveryMode.Broadcast);
        var settings = Assert.Single(Decode(ChannelLink.Encode(channel)).Settings);
        Assert.Equal(16u, settings.ModuleSettings.PositionPrecision);
    }

    [Fact]
    public void Encode_SaysAnExplicitZeroWhenBothSwitchesAreOff()
    {
        // A remembered precision must not leak, and the field must be present (older firmware reads a missing one as precise).
        var settings = Assert.Single(Decode(ChannelLink.Encode(new ChannelConfig("Ops", Own, 16))).Settings);
        Assert.NotNull(settings.ModuleSettings);
        Assert.Equal(0u, settings.ModuleSettings.PositionPrecision);
        Assert.Contains((byte)0x3A, settings.ToByteArray()); // field 7, length-delimited: present on the wire
    }

    [Fact]
    public void Encode_CapsAPreciseValueOnADefaultKey()
    {
        var settings = Assert.Single(Decode(ChannelLink.Encode(new ChannelConfig("LongFast", "AQ==", 32, PositionRequests: true, Number: 1, Mode: DeliveryMode.Broadcast))).Settings);
        Assert.Equal(15u, settings.ModuleSettings.PositionPrecision);
    }

    [Fact]
    public void ShareUrl_RoundTripsPrecisionAsRequestsOn_NeverBroadcasting()
    {
        var url = ChannelLink.ShareUrl("https://host/", new ChannelConfig("Ops", Own, 17, BroadcastPosition: true, PositionRequests: true));
        Assert.True(ChannelLink.TryParse(url, out var channels, out var error), error);
        Assert.Equal(new ChannelConfig("Ops", Own, 17, BroadcastPosition: false, PositionRequests: true), Assert.Single(channels));
    }

    [Fact]
    public void ShareUrl_RoundTripsOff_WithTheDefaultPrecisionRemembered()
    {
        var url = ChannelLink.ShareUrl("https://host/", new ChannelConfig("Ops", Own, 17));
        Assert.True(ChannelLink.TryParse(url, out var channels, out _));
        var c = Assert.Single(channels);
        Assert.False(c.PositionRequests);
        Assert.Equal(PositionPrecision.DefaultBits, c.PositionPrecision);
    }

    // ---- reading ----

    [Fact]
    public void TryParse_MissingModuleSettingsMeansOff()
    {
        var set = new ChannelSet();
        set.Settings.Add(Settings("Ops", Own, null));
        var c = ParseOne(set);
        Assert.False(c.SharesPosition);
        Assert.Equal(PositionPrecision.DefaultBits, c.PositionPrecision);
    }

    [Fact]
    public void TryParse_ExplicitZeroMeansOff()
    {
        var set = new ChannelSet();
        set.Settings.Add(Settings("Ops", Own, 0));
        Assert.False(ParseOne(set).SharesPosition);
    }

    [Theory]
    [InlineData(10u, 10)]
    [InlineData(13u, 13)]
    [InlineData(19u, 19)]
    [InlineData(32u, 32)]
    public void TryParse_ReadsThePrecisionOnAPrivateKey(uint wire, int expected)
    {
        var set = new ChannelSet();
        set.Settings.Add(Settings("Ops", Own, wire));
        var c = ParseOne(set);
        Assert.True(c.PositionRequests);
        Assert.False(c.BroadcastPosition);
        Assert.Equal(expected, c.PositionPrecision);
    }

    [Theory]
    [InlineData("AQ==")]
    [InlineData("")]
    public void TryParse_CapsAPreciseLinkOnADefaultKeyOrOpenChannel(string psk)
    {
        var set = new ChannelSet();
        set.Settings.Add(Settings("Pub", psk, 32));
        Assert.Equal(15, ParseOne(set).PositionPrecision);
    }

    [Fact]
    public void TryParse_ReadsEachChannelOfAMeshtasticLinkSeparately()
    {
        var set = new ChannelSet();
        set.Settings.Add(Settings("Primary", "AQ==", 13));
        set.Settings.Add(Settings("Family", Own, 0));
        set.Settings.Add(Settings("Hikers", OtherKey, 18));
        Assert.True(ChannelLink.TryParse($"https://meshtastic.org/e/#{Payload(set)}?add=true", out var channels, out var error), error);
        Assert.Equal(
            [new ChannelConfig("Primary", "AQ==", 13, PositionRequests: true), new ChannelConfig("Family", Own), new ChannelConfig("Hikers", OtherKey, 18, PositionRequests: true)],
            channels);
    }

    // ---- matching ----

    [Fact]
    public void Match_GoesByNameAndKey_WhateverTheLinkSaysAboutPosition()
    {
        ChannelConfig[] saved = [new("Off", Own), new("On", Own, 15, PositionRequests: true), new("Plain", "")];
        Assert.Equal(ChannelMatch.Joined, ChannelService.Match(saved, new ChannelConfig("Off", Own, 15, PositionRequests: true)));
        Assert.Equal(ChannelMatch.Joined, ChannelService.Match(saved, new ChannelConfig("On", Own)));
        Assert.Equal(ChannelMatch.Joined, ChannelService.Match(saved, new ChannelConfig("Plain", "AA=="))); // no key, written as Meshtastic's key number 0
        Assert.Equal(ChannelMatch.KeyDiffers, ChannelService.Match(saved, new ChannelConfig("On", OtherKey)));
        Assert.Equal(ChannelMatch.New, ChannelService.Match(saved, new ChannelConfig("on", Own)));
    }

    // ---- joining ----

    [Fact]
    public async Task Join_NewChannelSharesNoPosition_WhateverTheLinkAsks_AndRemembersItsPrecision()
    {
        await _channels.JoinAsync([new ChannelConfig("Ops", Own, 17, BroadcastPosition: true, PositionRequests: true)]);

        var ops = _channels.Find("Ops")!;
        Assert.False(ops.SharesPosition); // off until the user turns it on
        Assert.Equal(17, ops.PositionPrecision);
        Assert.Equal("LongFast", _channels.BroadcastChannel?.Name); // still
    }

    [Fact]
    public async Task Join_NewChannelFromAnOffLinkKeepsTheDefaultPrecision()
    {
        await _channels.JoinAsync([new ChannelConfig("Ops", Own, 17)]);
        var ops = _channels.Find("Ops")!;
        Assert.False(ops.SharesPosition);
        Assert.Equal(PositionPrecision.DefaultBits, ops.PositionPrecision);
    }

    [Fact]
    public async Task Join_NewChannelOnADefaultKeyIsCappedAt15()
    {
        ChannelLink.TryParse(ChannelLink.Encode(new ChannelConfig("Pub", "AQ==", 32, PositionRequests: true, Number: 1, Mode: DeliveryMode.Broadcast)), out var link, out _);
        await _channels.JoinAsync(link);
        Assert.Equal(15, _channels.Find("Pub")!.PositionPrecision);
    }

    [Fact]
    public async Task Join_NeverMakesAChannelBroadcast_WhenNothingBroadcasts()
    {
        await _channels.SetBroadcastAsync(null);
        await _channels.JoinAsync([new ChannelConfig("Ops", Own, 17, PositionRequests: true), new ChannelConfig("LongFast", "AQ==", 15, PositionRequests: true)]);
        Assert.Null(_channels.BroadcastChannel);
    }

    [Fact]
    public async Task Join_AChannelThatIsHere_ChangesNothing_WhateverTheLinkSays()
    {
        await _channels.SaveAsync([new("LongFast", "AQ==", 13), new("Ops", Own, 17, BroadcastPosition: true, PositionRequests: true, Number: 2)]);
        var before = _channels.Configs.ToList();
        _storage.Invocations.Clear();

        await _channels.JoinAsync([new ChannelConfig("Ops", Own, 12, PositionRequests: true, Number: 5), new ChannelConfig("LongFast", "AQ==")], replace: true);

        _storage.Verify(s => s.SetItemAsync("mesh_channels", It.IsAny<string>()), Times.Never);
        Assert.Equal(before, _channels.Configs);
    }

    [Fact]
    public async Task Join_AReplacedChannel_NoLongerSharesOurPosition()
    {
        await _channels.SaveAsync([new("LongFast", "AQ==", 13), new("Ops", Own, 32, BroadcastPosition: true, PositionRequests: true)]);

        await _channels.JoinAsync([new ChannelConfig("Ops", "AQ==", 32, PositionRequests: true)], replace: true);

        Assert.Equal(new ChannelConfig("Ops", "AQ==", 15), _channels.Find("Ops")); // capped for its key
        Assert.Null(_channels.BroadcastChannel);
    }

    // ---- wording ----

    [Fact]
    public void Includes_SaysWhatTheLinkCarries()
    {
        Assert.Equal($"Includes position sharing: {PositionPrecision.RadiusLabel(16)}", ChannelInviteText.Includes(new ChannelConfig("Ops", Own, 16, PositionRequests: true, Number: 1, Mode: DeliveryMode.Broadcast)));
        Assert.Equal(ChannelInviteText.NoPosition, ChannelInviteText.Includes(new ChannelConfig("Ops", Own, 16, PositionRequests: true))); // sent Direct: nobody asks there
        Assert.Equal("Includes position sharing: precise", ChannelInviteText.Includes(new ChannelConfig("Ops", Own, 32, true, true)));
        Assert.Equal(ChannelInviteText.NoPosition, ChannelInviteText.Includes(new ChannelConfig("Ops", Own, 16)));
    }

    [Fact]
    public void Includes_ShowsTheCapOnADefaultKey()
        => Assert.Equal($"Includes position sharing: {PositionPrecision.RadiusLabel(15)}", ChannelInviteText.Includes(new ChannelConfig("LongFast", "AQ==", 32, PositionRequests: true, Number: 1, Mode: DeliveryMode.Broadcast)));

    [Fact]
    public void AsksForPosition_IsWhatTheLinkAsks()
    {
        Assert.True(ChannelInviteText.AsksForPosition(new ChannelConfig("Ops", Own, 16, PositionRequests: true)));
        Assert.True(ChannelInviteText.AsksForPosition(new ChannelConfig("Ops", Own, 32, BroadcastPosition: true)));
        Assert.False(ChannelInviteText.AsksForPosition(new ChannelConfig("Ops", Own)));
        Assert.False(ChannelInviteText.AsksForPosition(new ChannelConfig("Ops", Own, 16))); // a remembered precision while off does not count
    }

    [Fact]
    public void TheJoinPopup_SaysHowFinely_AndWhereItStops()
    {
        Assert.Equal("Members see your precise position on the map.", ChannelInviteText.WouldShareLocation(new ChannelConfig("Ops", Own, 32), null));
        Assert.Equal($"Members see your position to {PositionPrecision.RadiusLabel(16)} on the map. It stops in Hike: one channel at a time.",
            ChannelInviteText.WouldShareLocation(new ChannelConfig("Ops", Own, 16), "Hike"));
    }
}
