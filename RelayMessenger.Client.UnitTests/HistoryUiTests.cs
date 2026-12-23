using RelayMessenger.Client.Services.History;
using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class HistoryUiTests
{
    private static readonly DateTime Now = new(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);

    private static NodeStateModel Node(uint id, double lat, DateTime ts)
        => new() { Id = id, Latitude = lat, Longitude = -93, Timestamp = ts, LastSeen = ts };

    // ---- NodeService: channel recording ----

    [Fact]
    public void NodesOnChannel_OnlyThatChannel()
    {
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        nodes.UpdateLocalNodeList(Node(1, 45, Now), "LongFast");
        nodes.UpdateLocalNodeList(Node(2, 46, Now), "Other");
        nodes.UpdateLocalNodeList(Node(3, 47, Now), null); // a DM / unknown source

        Assert.Equal([1u], nodes.GetNodesOnChannels(["LongFast"]).Select(p => p.Node).Select(n => n.Id));
        Assert.Equal(3, nodes.GetNodes().Count); // the Nodes tab still has everyone
    }

    [Fact]
    public void NodesOnChannel_NewerOtherChannelReport_DoesNotHidePrimaryOne()
    {
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        nodes.UpdateLocalNodeList(Node(1, 45, Now), "LongFast");
        nodes.UpdateLocalNodeList(Node(1, 50, Now.AddMinutes(5)), "Other");

        Assert.Equal(45, Assert.Single(nodes.GetNodesOnChannels(["LongFast"]).Select(p => p.Node)).Latitude);
    }

    [Fact]
    public void NodesOnChannel_IsLastWriteWins()
    {
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        nodes.UpdateLocalNodeList(Node(1, 46, Now.AddMinutes(1)), "LongFast");
        nodes.UpdateLocalNodeList(Node(1, 45, Now), "LongFast"); // older, arrives late (history)

        Assert.Equal(46, Assert.Single(nodes.GetNodesOnChannels(["LongFast"]).Select(p => p.Node)).Latitude);
    }

    [Fact]
    public void NodesOnChannel_UsesKnownLongName()
    {
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        nodes.UpdateLocalNodeList(Node(1, 45, Now), "LongFast");
        nodes.UpdateUser(new MeshUser(1, "Alice", "AL", null, "", Now));

        Assert.Equal("Alice", Assert.Single(nodes.GetNodesOnChannels(["LongFast"]).Select(p => p.Node)).Name);
    }

    // ---- MapOverlayBuilder: checked-channel filter ----

    private static MeshWaypoint Wp(uint id, string? channel) => new(id, 1, 45, -93, "w" + id, "", 0, null, Now, 0, channel);

    [Fact]
    public void Waypoints_OnlyCheckedChannelsShown()
    {
        var p = MapOverlayBuilder.Build(new MapOverlaySettings(), [], [], [Wp(1, "LongFast"), Wp(2, "Other"), Wp(3, null), Wp(4, "Third")],
            id => $"n{id}", Now, channels: ["LongFast", "Third"]);

        Assert.Equal([1u, 4u], p.Waypoints.Select(w => w.Id));
        Assert.Equal("LongFast", p.Waypoints[0].Places);
    }

    [Fact]
    public void Waypoints_NothingChecked_NoneShown_AndTheWaypointsToggleStillHidesAll()
    {
        var all = new[] { Wp(1, "LongFast"), Wp(2, "Other") };

        Assert.Empty(MapOverlayBuilder.Build(new MapOverlaySettings(), [], [], all, id => $"n{id}", Now, channels: []).Waypoints);
        Assert.Empty(MapOverlayBuilder.Build(new MapOverlaySettings(Waypoints: false), [], [], all, id => $"n{id}", Now, channels: ["LongFast", "Other"]).Waypoints);
    }

    [Fact]
    public void Waypoints_NoChannelListGiven_NoFilter()
    {
        var p = MapOverlayBuilder.Build(new MapOverlaySettings(), [], [], [Wp(1, "LongFast"), Wp(3, null)], id => $"n{id}", Now);

        Assert.Equal(2, p.Waypoints.Count);
    }

    [Fact]
    public void OnChannels_DirectMessageIsNeverOnAChannel()
    {
        Assert.False(MapOverlayBuilder.OnChannels(null, ["LongFast"]));
        Assert.True(MapOverlayBuilder.OnChannels("LongFast", ["LongFast", "Other"]));
        Assert.False(MapOverlayBuilder.OnChannels("Other", ["LongFast"]));
        Assert.True(MapOverlayBuilder.OnChannels("Other", null));
    }

    [Fact]
    public void PrecisionCircles_AreOnByDefault()
    {
        Assert.True(new MapOverlaySettings().PrecisionCircles);
        var p = MapOverlayBuilder.Build(new MapOverlaySettings(), [new NodeStateModel { Id = 1, Latitude = 45, Longitude = -93, PrecisionBits = 14, LastSeen = Now }], [], [], id => $"n{id}", Now);
        Assert.Single(p.Precision);
    }

    [Fact]
    public void Overlays_FollowTheNodesGiven_NotTheOnesLeftOut()
    {
        // Circles, links and heat are built from the visible nodes only: a node on an unchecked channel is not passed in.
        var visible = new NodeStateModel { Id = 1, Latitude = 45, Longitude = -93, PrecisionBits = 14, LastSeen = Now };
        var hiddenLink = new NodeLink(1, 2, 3f, Now);
        var p = MapOverlayBuilder.Build(new MapOverlaySettings(true, true, true, true), [visible], [hiddenLink], [], id => $"n{id}", Now);

        Assert.Single(p.Precision);
        Assert.Empty(p.Links);   // its other end is not shown
        Assert.Single(p.Heat);
    }

    // ---- HistoryNotice ----

    [Fact]
    public void Warning_OnlyWhenStored_AndDefaultKeyIsStronger()
    {
        var stored = new ConversationStatus("c", true);
        Assert.Null(HistoryNotice.Warning(null, "AQ=="));
        Assert.Contains("Only this conversation's members", HistoryNotice.Warning(stored, "AAECAwQFBgcICQoLDA0ODw=="));
        Assert.Contains("public default key", HistoryNotice.Warning(stored, "AQ=="));
        Assert.Contains("it has no encryption", HistoryNotice.Warning(stored, ""));
    }

    [Theory]
    [InlineData("AQ==", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("not base64!", false)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAA==", false)]
    public void IsDefaultKey(string? psk, bool expected) => Assert.Equal(expected, HistoryNotice.IsDefaultKey(psk));

    // ---- The thread's top: the loading row and streaming below the oldest kept message ----

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]  // nothing left to bring
    [InlineData(false, true, false)]  // this device does not load the conversation
    [InlineData(false, false, false)]
    public void LoadingEarlierRow_OnlyWhileLoadingAndAHoleIsOpen(bool loads, bool hasHole, bool expected)
        => Assert.Equal(expected, HistoryNotice.ShowLoadingEarlier(loads, hasHole));

    [Fact]
    public void LoadingEarlierText_IsTheQuietRowWording() => Assert.Equal("Loading earlier messages…", HistoryNotice.LoadingEarlierText);

    private static ChatMessage Msg(uint id, long? relayMs)
        => new(id, 1, 0, "A", "hi", "LongFast", false, false, Now.AddMinutes(id), relayMs);

    [Fact]
    public void StreamBelow_UsesTheLowestRelayTime_WhateverTheSendersClocksSay()
        => Assert.Equal(1000L, HistoryNotice.StreamBelowFrom([Msg(1, 2000), Msg(2, 1000), Msg(3, 3000)], loads: true, alreadyAsked: false, trimmed: true));

    [Fact]
    public void AThread_DrawsOnlyItsNewestMessages_NewestFirst()
    {
        ChatMessage[] all = [Msg(1, 1), Msg(2, 2), Msg(3, 3)];
        Assert.Equal([3u, 2u], HistoryNotice.NewestFirst(all, 2).Select(m => m.PacketId));
        Assert.Equal([3u, 2u, 1u], HistoryNotice.NewestFirst(all, 10).Select(m => m.PacketId));
        Assert.Empty(HistoryNotice.NewestFirst([], 10));
    }

    [Fact]
    public void StreamBelow_NotAsked_WhenTheArchiveNeverTrimmedIt()
        => Assert.Null(HistoryNotice.StreamBelowFrom([Msg(1, 1000), Msg(2, 2000)], loads: true, alreadyAsked: false, trimmed: false));

    [Fact]
    public void StreamBelow_NotWhenLoadingIsOff()
        => Assert.Null(HistoryNotice.StreamBelowFrom([Msg(1, 1000)], loads: false, alreadyAsked: false, trimmed: true));

    [Fact]
    public void StreamBelow_OncePerConversation()
        => Assert.Null(HistoryNotice.StreamBelowFrom([Msg(1, 1000)], loads: true, alreadyAsked: true, trimmed: true));

    [Fact]
    public void StreamBelow_NotForAnEmptyThread()
        => Assert.Null(HistoryNotice.StreamBelowFrom([], loads: true, alreadyAsked: false, trimmed: true));

    [Fact]
    public void StreamBelow_NotWhenNoMessageHasARelayTime()
        => Assert.Null(HistoryNotice.StreamBelowFrom([Msg(1, null), Msg(2, null)], loads: true, alreadyAsked: false, trimmed: true));

    [Fact]
    public void ConversationLabel_ChannelAndDm()
    {
        Assert.Equal("LongFast", HistoryNotice.ConversationLabel(ConversationId.Channel("LongFast", 8).ToString()));
        Assert.Equal("DM !00000001 / !00000002", HistoryNotice.ConversationLabel(ConversationId.Direct(2, 1).ToString()));
        // A web app's DM is filed by its two public keys; the nodes they make only name it.
        var keys = ConversationId.DirectKeys(TestIds.Identity(1).PublicKey, TestIds.Identity(2).PublicKey);
        var (lo, hi) = (MeshNodeNumber.FromPublicKey(Convert.FromHexString(keys.KeyLo!)), MeshNodeNumber.FromPublicKey(Convert.FromHexString(keys.KeyHi!)));
        Assert.Equal($"DM !{lo:x8} / !{hi:x8}", HistoryNotice.ConversationLabel(keys.ToString()));
        Assert.Equal("LongFast", HistoryNotice.ConversationLabel(TestIds.Channel("LongFast", "AQ=="))); // a kept channel, by its key id
        Assert.Equal("Direct channel 8c81ab4e…", HistoryNotice.ConversationLabel("dc:8c81ab4e" + new string('0', 56))); // its id tells no name
        Assert.Equal("junk", HistoryNotice.ConversationLabel("junk"));
    }

    [Fact]
    public void AccessText() => Assert.Equal(["Admin", "Anonymous"],
        new[] { ServicesAccess.Admin, ServicesAccess.Anonymous }.Select(HistoryNotice.AccessText));

    // ---- Status helper ----

    private static ConversationStatus St(bool stored = false) => new("c", stored);

    // ---- Load switch and cloud (docs/history-switch-plan.md) ----

    [Fact]
    public void LoadSwitch_StoredAndLoading_IsOnAndBright()
    {
        var s = HistoryNotice.LoadSwitch(St(stored: true), loading: true);
        Assert.Equal((HistoryNotice.LoadLook.On, true, true), (s.Look, s.On, s.Enabled));
        Assert.Contains("on", s.Text);
    }

    [Fact]
    public void LoadSwitch_StoredButTurnedOff_IsMutedOffAndEnabled()
    {
        var s = HistoryNotice.LoadSwitch(St(stored: true), loading: false);
        Assert.Equal((HistoryNotice.LoadLook.Off, false, true), (s.Look, s.On, s.Enabled));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LoadSwitch_NotStoredOrUnknown_IsGreyOffAndDisabled_WhateverTheSavedChoice(bool loading)
    {
        foreach (var status in new[] { null, St() })
        {
            var s = HistoryNotice.LoadSwitch(status, loading);
            Assert.Equal((HistoryNotice.LoadLook.Disabled, false, false), (s.Look, s.On, s.Enabled));
        }
        Assert.Contains("offline", HistoryNotice.LoadSwitch(null, loading).Text);
        Assert.Contains("not stored", HistoryNotice.LoadSwitch(St(), loading).Text);
    }

    [Theory]
    [InlineData(ApprovalState.Unknown, false, "Unknown (offline)")]
    [InlineData(ApprovalState.None, false, "Not stored on the server.")]
    [InlineData(ApprovalState.Pending, false, "Waiting for the admin's approval.")]
    [InlineData(ApprovalState.Denied, false, "Not approved by the admin.")]
    [InlineData(ApprovalState.Approved, false, "Kept on the server for its members.")]
    [InlineData(ApprovalState.Approved, true, "Kept on the server until both of you have it.")]
    public void StatusText_ByApproval(ApprovalState state, bool direct, string text) => Assert.Equal(text, HistoryNotice.StatusText(state, direct));

    [Fact]
    public void CloudIcon_FollowsTheLoadSwitch()
    {
        Assert.Equal("bi-cloud-check-fill", HistoryNotice.CloudIcon(St(stored: true), loading: true));
        Assert.Equal("bi-cloud-check", HistoryNotice.CloudIcon(St(stored: true), loading: false));
        Assert.Equal("bi-cloud-slash", HistoryNotice.CloudIcon(St(), loading: true));
        Assert.Equal("bi-cloud-slash", HistoryNotice.CloudIcon(null, loading: true));
    }

    [Fact]
    public void CloudStored_IsGreenWhenStored_GreyOtherwise()
    {
        Assert.True(HistoryNotice.CloudStored(St(stored: true)));
        Assert.False(HistoryNotice.CloudStored(St()));
        Assert.False(HistoryNotice.CloudStored(null));
    }

    [Fact]
    public void CloudLabel_SaysStoredAndLoading()
    {
        Assert.Equal("History: stored, loading", HistoryNotice.CloudLabel(St(stored: true), loading: true));
        Assert.Equal("History: stored, not loading", HistoryNotice.CloudLabel(St(stored: true), loading: false));
        Assert.Equal("History: not stored", HistoryNotice.CloudLabel(St(), loading: true));
        Assert.Equal("History: not stored", HistoryNotice.CloudLabel(null, loading: false));
    }

    [Fact]
    public void TheHistoryWarning_SaysWhoCanRead()
    {
        Assert.StartsWith("Only this conversation's members", HistoryNotice.StoreWarning(false));
        Assert.StartsWith("The server holds a message only until", HistoryNotice.StoreWarning(false, direct: true));
        Assert.Contains("public default key", HistoryNotice.StoreWarning(true));
        Assert.Contains("knows the name", HistoryNotice.StoreWarning(false, keyless: true));
        Assert.Contains("from when they joined", HistoryNotice.WhoCanReadSummary);
    }

    [Fact]
    public void KeyCheck_MatchDifferentNoRecord()
    {
        var key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var b64 = Convert.ToBase64String(key);
        var other = Convert.ToBase64String(Enumerable.Range(2, 32).Select(i => (byte)i).ToArray());

        Assert.Equal(HistoryNotice.KeyMatch.Matches, HistoryNotice.CheckKey(b64, key));
        Assert.Equal(HistoryNotice.KeyMatch.Different, HistoryNotice.CheckKey(other, key));
        Assert.Equal(HistoryNotice.KeyMatch.Different, HistoryNotice.CheckKey("not base64!", key));
        Assert.Equal(HistoryNotice.KeyMatch.NoRecord, HistoryNotice.CheckKey(b64, null));
        Assert.Equal(HistoryNotice.KeyMatch.NoRecord, HistoryNotice.CheckKey(b64, []));

        Assert.Equal("✓ Matches the key you have for Alice", HistoryNotice.KeyCheckText(HistoryNotice.KeyMatch.Matches, "Alice"));
        Assert.Equal("⚠ Different key from the one you have for Alice", HistoryNotice.KeyCheckText(HistoryNotice.KeyMatch.Different, "Alice"));
        Assert.Equal("No key on record — confirm the last characters with them", HistoryNotice.KeyCheckText(HistoryNotice.KeyMatch.NoRecord, "Alice"));
    }

    [Fact]
    public void Fingerprint_IsTheLastSixCharactersWithoutPadding()
    {
        Assert.Equal("abcdef", HistoryNotice.Fingerprint("XXXXabcdef="));
        Assert.Equal("abc", HistoryNotice.Fingerprint("abc"));
        Assert.Equal("", HistoryNotice.Fingerprint(null));
    }
}
