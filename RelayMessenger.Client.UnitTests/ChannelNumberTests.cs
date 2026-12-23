using Google.Protobuf;
using Meshtastic.Protobufs;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>A channel's number and how it gets one, the links that carry it, and joining (docs/conversation-modes-plan.md §4.2).</summary>
public class ChannelNumberTests
{
    private static readonly string KeyA = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());
    private static readonly string KeyB = Convert.ToBase64String(Enumerable.Repeat((byte)9, 16).ToArray());

    private readonly ChannelService _channels = new(new Mock<IStorageInterop>().Object, NullLogger<ChannelService>.Instance);

    private static IReadOnlyList<ChannelConfig> Read(string link)
    {
        Assert.True(ChannelLink.TryParse(link, out var channels, out var error), error);
        return channels;
    }

    private static string MeshtasticPayload(params string[] names)
    {
        var set = new ChannelSet();
        foreach (var name in names) set.Settings.Add(new ChannelSettings { Name = name, Psk = ByteString.CopyFrom(Convert.FromBase64String(KeyA)) });
        return LinkPayload.Encode(set.ToByteArray());
    }

    // ---- The number ----

    [Fact]
    public async Task AChannelThatIsMadeOrJoined_IsDirect_AndOnlyBroadcastsWithBothTheChoiceAndANumber()
    {
        Assert.Equal((null, DeliveryMode.Direct), (_channels.Configs[0].Number, _channels.Configs[0].SendsAs)); // the default channel too
        await _channels.JoinAsync(Read(ChannelLink.ShareUrl("https://host/", new ChannelConfig("Ops", KeyA).OnAir(4))));
        Assert.Equal((4, DeliveryMode.Direct), (_channels.Find("Ops")!.Number, _channels.Find("Ops")!.SendsAs)); // how the sharer sends is not in the link

        await _channels.SetModeAsync("Ops", DeliveryMode.Broadcast);
        Assert.Equal(DeliveryMode.Broadcast, _channels.Find("Ops")!.SendsAs);
        await _channels.SetNumberAsync("Ops", null);
        Assert.Equal(DeliveryMode.Direct, _channels.Find("Ops")!.SendsAs);
        await _channels.SetNumberAsync("Ops", 2); // the choice held
        Assert.Equal(DeliveryMode.Broadcast, _channels.Find("Ops")!.SendsAs);
        await _channels.SetModeAsync("Ops", DeliveryMode.Direct);
        Assert.Equal((2, DeliveryMode.Direct), (_channels.Find("Ops")!.Number, _channels.Find("Ops")!.SendsAs)); // the number is the channel's and stays
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(8)]
    public async Task ANumber_IsOneOfMeshtasticsEight(int number)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _channels.SetNumberAsync("Default", number));
        await Assert.ThrowsAsync<ArgumentException>(() => _channels.SaveAsync([new ChannelConfig("A", "", Number: number)]));
    }

    [Fact]
    public async Task TheLowestNumberIsPrimary_AndTheFirstFreeOneIsOffered()
    {
        Assert.Null(_channels.Primary);
        Assert.Equal(0, _channels.FirstFreeNumber);
        await _channels.SaveAsync([new("Zed", ""), new("Two", "", Number: 2), new("B", "", Number: 0), new("Any", ""), new("A", "", Number: 0)]);
        Assert.Equal(["A", "B", "Two", "Any", "Zed"], _channels.ByNumber.Select(c => c.Name)); // by number, then by name; Direct only ones last
        Assert.Equal("A", _channels.Primary?.Name);
        Assert.Equal(1, _channels.FirstFreeNumber);

        await _channels.SaveAsync(Enumerable.Range(0, 8).Select(n => new ChannelConfig($"C{n}", "", Number: n)));
        Assert.Equal(7, _channels.FirstFreeNumber); // all taken: numbers can be shared
    }

    [Fact]
    public async Task NamesAreUniqueOnADevice()
    {
        await _channels.SaveAsync([new("A", KeyA)]);
        await Assert.ThrowsAsync<ArgumentException>(() => _channels.SaveAsync([new("A", KeyA), new(" A", KeyB)]));
        Assert.Equal(KeyA, Assert.Single(_channels.Configs).Psk);
    }

    // ---- Links ----

    [Fact]
    public async Task Joining_TakesTheNumberFromTheLink()
    {
        await _channels.SaveAsync([new("Ridge", KeyA, Number: 1), new("Camp", KeyA)]);

        await _channels.JoinAsync(Read($"https://host/#channel={ChannelLink.Encode(new ChannelConfig("Hikers", KeyB))}&number=1"));
        await _channels.JoinAsync(Read($"https://host/#channel={ChannelLink.Encode(new ChannelConfig("Plain", KeyB))}"));

        Assert.Equal([("Ridge", 1), ("Camp", null), ("Hikers", 1), ("Plain", (int?)null)], _channels.Configs.Select(c => (c.Name, c.Number))); // nothing overwritten for a number
        Assert.All(_channels.Configs, c => Assert.Equal(DeliveryMode.Direct, c.SendsAs));
    }

    [Fact]
    public void ALink_CarriesTheNumber_BesideNotify_AndWithoutOneNone()
    {
        var url = ChannelLink.ShareUrl("https://host/", new ChannelConfig("Ops", KeyA, Notify: true, Number: 1));
        Assert.EndsWith("&number=1&notify=1", url);
        Assert.Equal(new ChannelConfig("Ops", KeyA, Notify: true, Number: 1), Assert.Single(Read(url)));
        Assert.DoesNotContain("number", ChannelLink.ShareUrl("https://host/", new ChannelConfig("Ops", KeyA)));

        // Taken out of the address together, so a reload does not offer it again.
        Assert.True(ChannelLink.TryTakeFromUri(url + "&x=1", out var link, out var clean));
        Assert.Equal("https://host/#x=1", clean);
        Assert.Equal(1, Assert.Single(Read(link)).Number);
        Assert.True(ChannelLink.TryTakeFromUri("https://host/?number=3", out var alone, out clean));
        Assert.Equal("https://host/", clean);
        Assert.False(ChannelLink.TryParse(alone, out _, out _));
    }

    [Theory]
    [InlineData("8")]
    [InlineData("-1")]
    [InlineData("12")]
    [InlineData("")]
    [InlineData("one")]
    public void ALinkWithNoUsableNumber_GivesNone(string number)
        => Assert.Null(Assert.Single(Read($"https://host/#channel={ChannelLink.Encode(new ChannelConfig("Ops", KeyA))}&number={number}")).Number);

    [Fact]
    public void AMeshtasticSet_TakesItsNumbersFromItsOrder()
    {
        var payload = MeshtasticPayload("Zero", "One", "Two");
        (string, int?)[] numbered = [("Zero", 0), ("One", 1), ("Two", 2)], none = [("Zero", null), ("One", null), ("Two", null)];
        Assert.Equal(numbered, Read($"https://meshtastic.org/e/#{payload}").Select(c => (c.Name, c.Number)));
        foreach (var adds in new[] { $"https://meshtastic.org/e/?add=true#{payload}", $"https://meshtastic.org/e/#{payload}?add=true", $"https://meshtastic.org/e/#{payload}?source=ios&add=true" })
            Assert.Equal(none, Read(adds).Select(c => (c.Name, c.Number)));
        Assert.Equal(numbered, Read($"https://meshtastic.org/e/?add=false#{payload}").Select(c => (c.Name, c.Number)));
        Assert.Equal(none, Read(payload).Select(c => (c.Name, c.Number)));                                   // the bare payload does not say what it is
        Assert.Equal(none, Read($"https://host/#channel={payload}&number=5").Select(c => (c.Name, c.Number))); // one number for several channels says nothing
    }

    [Fact]
    public void TheLinkForARadio_IsMeshtastics_AndAddsTheChannel()
    {
        var url = ChannelLink.RadioUrl(new ChannelConfig("Ops", KeyA, 16, PositionRequests: true, Number: 3, Notify: true, Mode: DeliveryMode.Broadcast));
        Assert.StartsWith("https://meshtastic.org/e/?add=true#", url);
        var settings = Assert.Single(ChannelSet.Parser.ParseFrom(LinkPayload.Decode(url.Split('#')[1])).Settings);
        Assert.Equal(("Ops", KeyA, 16u), (settings.Name, Convert.ToBase64String(settings.Psk.ToByteArray()), settings.ModuleSettings.PositionPrecision));
        Assert.Equal(new ChannelConfig("Ops", KeyA, 16, PositionRequests: true), Assert.Single(Read(url)));

        // Added after others, an empty key would mean the primary channel's: no encryption is said with key number 0.
        var open = ChannelSet.Parser.ParseFrom(LinkPayload.Decode(ChannelLink.RadioUrl(new ChannelConfig("Open", "")).Split('#')[1])).Settings[0];
        Assert.Equal([0], open.Psk.ToByteArray());
    }

    // ---- A name that is here with another key ----

    [Fact]
    public async Task ANameWithAnotherKey_IsReplaced_OnlyAfterAYes()
    {
        var relay = new FakeRelay();
        var peer = await DirectPeer.StartAsync(relay, "Ann");
        await peer.Channels.SaveAsync([new ChannelConfig("Ridge", KeyA).OnAir(1), new ChannelConfig("Camp", KeyA)]);
        await peer.Router.SendTextAsync("of the old Ridge", "Ridge");
        await peer.Router.SendTextAsync("of Camp", "Camp");
        peer.Conversations.SetReadMarker(ConversationKey.ForChannel("Ridge"), 5_000);
        ChannelConfig[] offered = [new("Ridge", KeyB, Number: 6), new("New", KeyB)];
        Assert.Equal([ChannelMatch.KeyDiffers, ChannelMatch.New], offered.Select(peer.Channels.Match));

        await peer.Channels.JoinAsync(offered); // nobody said yes: the others are joined, Ridge stays as it is
        Assert.Equal((KeyA, 1, DeliveryMode.Broadcast), (peer.Channels.Find("Ridge")!.Psk, peer.Channels.Find("Ridge")!.Number, peer.Channels.Find("Ridge")!.SendsAs));
        Assert.NotNull(peer.Channels.Find("New"));
        Assert.Single(peer.Channel("Ridge"));

        await peer.Channels.JoinAsync(offered, replace: true);
        Assert.Equal(new ChannelConfig("Ridge", KeyB, Number: 6), peer.Channels.Find("Ridge")); // the link's channel, Direct at first
        Assert.Empty(peer.Channel("Ridge"));                                                     // its messages went with it
        Assert.Single(peer.Channel("Camp"));
        await peer.Archive.FlushAsync();
        Assert.DoesNotContain(peer.Store.Rows.Values, m => m.Channel == "Ridge");
        Assert.False(peer.Archive.ReadMarkers.ContainsKey(MessageTombstones.ConversationId(ConversationKey.ForChannel("Ridge"))));
    }

    [Fact]
    public void TheQuestion_NamesTheChannel_AndSaysWhatYesDoes()
    {
        Assert.Equal("Ridge is on this device with another key.", ChannelInviteText.OtherKey("Ridge"));
        Assert.Equal("Replace", ChannelInviteText.Replace);
        Assert.Contains("with its messages on this device", ChannelInviteText.WhatReplaceDoes(1));
        Assert.Contains("those channels, with their messages", ChannelInviteText.WhatReplaceDoes(2));
    }

    // ---- What the user reads before going on the air ----

    [Theory]
    [InlineData("AQ==", true)]
    [InlineData("", true)]
    [InlineData("BwcHBwcHBwcHBwcHBwcHBw==", false)]
    public void BeforeBroadcast_TheAppSaysWhoCanSeeAndWhoCanRead(string psk, bool anyoneReads)
    {
        var warning = ChannelSendingText.Warning(psk);
        Assert.Contains("everyone on this server can see that you send", warning);
        Assert.Equal(anyoneReads, warning.Contains("anyone can read it"));
    }

    [Theory]
    [InlineData(WebChannelStatus.Ready, true)]
    [InlineData(WebChannelStatus.Waiting, true)] // on its way, or offline: what is written waits
    [InlineData(WebChannelStatus.OverLimit, false)]
    [InlineData(WebChannelStatus.Unproven, false)]
    public void WhatStandsInDirectsWay_IsSaid(WebChannelStatus status, bool fine)
        => Assert.Equal(fine, ChannelSendingText.DirectProblem(status) is null);
}
