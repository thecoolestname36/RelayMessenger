using RelayMessenger.Client.Services.History;
using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Services;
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
        Assert.Equal("LongFast", p.Waypoints[0].Channel);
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
        var stored = new ConversationStatus("c", true, true);
        Assert.Null(HistoryNotice.Warning(null, false));
        Assert.Contains("Only this conversation's members", HistoryNotice.Warning(stored, false));
        Assert.Contains("public default key", HistoryNotice.Warning(stored, true));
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
        Assert.Equal("junk", HistoryNotice.ConversationLabel("junk"));
    }

    [Fact]
    public void AccessText() => Assert.Equal(["Admin", "Anonymous", "Approved"],
        new[] { ServicesAccess.Admin, ServicesAccess.Anonymous, ServicesAccess.Approved }.Select(HistoryNotice.AccessText));

    // ---- Status helper ----

    private static ConversationStatus St(bool stored = false, bool kept = false, bool mine = false, string? request = null)
        => new("c", stored || kept || mine, kept, mine, request);

    // ---- Load switch, keeper button, cloud (docs/history-switch-plan.md) ----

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
        var s = HistoryNotice.LoadSwitch(St(kept: true), loading: false);
        Assert.Equal((HistoryNotice.LoadLook.Off, false, true), (s.Look, s.On, s.Enabled));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LoadSwitch_NotStoredOrUnknown_IsGreyOffAndDisabled_WhateverTheSavedChoice(bool loading)
    {
        foreach (var status in new[] { null, St(), St(request: AccessRequestStates.Pending) })
        {
            var s = HistoryNotice.LoadSwitch(status, loading);
            Assert.Equal((HistoryNotice.LoadLook.Disabled, false, false), (s.Look, s.On, s.Enabled));
        }
        Assert.Contains("offline", HistoryNotice.LoadSwitch(null, loading).Text);
        Assert.Contains("not stored", HistoryNotice.LoadSwitch(St(), loading).Text);
    }

    [Fact]
    public void Keeper_OfflineWhenNotConnectedOrNoStatus_ApartFromWaiting()
    {
        foreach (var k in new[]
        {
            HistoryNotice.Keeper(St(stored: true, mine: true), ServicesAccess.Approved, connected: false),
            HistoryNotice.Keeper(null, ServicesAccess.Approved, connected: true),
            HistoryNotice.Keeper(St(request: AccessRequestStates.Pending), ServicesAccess.Anonymous, connected: false),
        })
        {
            Assert.Equal((HistoryNotice.KeeperLook.Offline, false, HistoryNotice.KeeperAction.None, false, "bi-bookmark"),
                (k.Look, k.Enabled, k.Tap, k.Confirm, k.Icon));
            Assert.Contains("offline", k.Label);
        }
    }

    [Fact]
    public void Keeper_PendingRequest_IsWaitingNotOffline()
    {
        var k = HistoryNotice.Keeper(St(request: AccessRequestStates.Pending), ServicesAccess.Anonymous, connected: true);
        Assert.Equal((HistoryNotice.KeeperLook.Waiting, false, HistoryNotice.KeeperAction.None, "bi-bookmark"), (k.Look, k.Enabled, k.Tap, k.Icon));
        Assert.Contains("waiting for approval", k.Label);
        Assert.DoesNotContain("offline", k.Label);
        Assert.Null(k.Note);
    }

    [Fact]
    public void Keeper_Mine_IsGreenFilled_ReleaseConfirmsOnlyWhenTheAdminDoesNotKeepIt()
    {
        var mine = HistoryNotice.Keeper(St(stored: true, mine: true), ServicesAccess.Approved, connected: true);
        Assert.Equal((HistoryNotice.KeeperLook.Keeper, true, HistoryNotice.KeeperAction.Release, true, "bi-bookmark-fill"),
            (mine.Look, mine.Enabled, mine.Tap, mine.Confirm, mine.Icon));
        Assert.Contains("keep", mine.Label);

        var alsoAdmin = HistoryNotice.Keeper(St(kept: true, mine: true), ServicesAccess.Admin, connected: true);
        Assert.Equal((HistoryNotice.KeeperLook.Keeper, HistoryNotice.KeeperAction.Release, false), (alsoAdmin.Look, alsoAdmin.Tap, alsoAdmin.Confirm));
    }

    [Fact]
    public void Keeper_NotAKeeper_ApprovedAndAdminLease_AnonymousRequests_AlwaysConfirm()
    {
        foreach (var access in new[] { ServicesAccess.Approved, ServicesAccess.Admin })
        {
            var k = HistoryNotice.Keeper(St(stored: true), access, connected: true);
            Assert.Equal((HistoryNotice.KeeperLook.NotKeeper, true, HistoryNotice.KeeperAction.Lease, true, "bi-bookmark"),
                (k.Look, k.Enabled, k.Tap, k.Confirm, k.Icon));
        }
        var anon = HistoryNotice.Keeper(St(), ServicesAccess.Anonymous, connected: true);
        Assert.Equal((HistoryNotice.KeeperLook.NotKeeper, true, HistoryNotice.KeeperAction.Request, true), (anon.Look, anon.Enabled, anon.Tap, anon.Confirm));
        Assert.Null(anon.Note);
    }

    [Fact]
    public void Keeper_AdminKeptChannel_StillOffersKeeping()
    {
        var k = HistoryNotice.Keeper(St(kept: true), ServicesAccess.Approved, connected: true);
        Assert.Equal((HistoryNotice.KeeperLook.NotKeeper, true, HistoryNotice.KeeperAction.Lease, true), (k.Look, k.Enabled, k.Tap, k.Confirm));
    }

    [Fact]
    public void Keeper_Denied_IsYellowAgainWithANoteToAskAgain()
    {
        var k = HistoryNotice.Keeper(St(request: AccessRequestStates.Denied), ServicesAccess.Anonymous, connected: true);
        Assert.Equal((HistoryNotice.KeeperLook.NotKeeper, true, HistoryNotice.KeeperAction.Request), (k.Look, k.Enabled, k.Tap));
        Assert.Equal("Not approved by the admin. Tap to ask again", k.Note);
    }

    [Fact]
    public void StatusText_ByStatus()
    {
        Assert.Equal("Unknown (offline)", HistoryNotice.StatusText(null));
        Assert.Equal("Stored · kept by the admin", HistoryNotice.StatusText(St(kept: true)));
        Assert.Equal("Stored · kept by the admin", HistoryNotice.StatusText(St(kept: true, mine: true)));
        Assert.Equal("Stored", HistoryNotice.StatusText(St(stored: true, mine: true)));
        Assert.Equal("Stored · by another user", HistoryNotice.StatusText(St(stored: true)));
        Assert.Equal("Not stored on the server", HistoryNotice.StatusText(St()));
        Assert.Equal("Waiting for the admin's approval", HistoryNotice.StatusText(St(request: AccessRequestStates.Pending)));
        Assert.Equal("Not approved by the admin", HistoryNotice.StatusText(St(request: AccessRequestStates.Denied)));
    }

    [Fact]
    public void CloudIcon_FollowsTheLoadSwitch_NotTheKeeperButton()
    {
        Assert.Equal("bi-cloud-check-fill", HistoryNotice.CloudIcon(St(stored: true), loading: true));
        Assert.Equal("bi-cloud-check-fill", HistoryNotice.CloudIcon(St(kept: true, mine: true), loading: true));
        Assert.Equal("bi-cloud-check", HistoryNotice.CloudIcon(St(stored: true, mine: true), loading: false));
        Assert.Equal("bi-cloud-check", HistoryNotice.CloudIcon(St(kept: true), loading: false));
        Assert.Equal("bi-cloud-slash", HistoryNotice.CloudIcon(St(), loading: true));
        Assert.Equal("bi-cloud-slash", HistoryNotice.CloudIcon(St(request: AccessRequestStates.Pending), loading: false));
        Assert.Equal("bi-cloud-slash", HistoryNotice.CloudIcon(null, loading: true));
    }

    [Fact]
    public void CloudStored_IsGreenWhenStored_GreyOtherwise()
    {
        Assert.True(HistoryNotice.CloudStored(St(stored: true)));
        Assert.True(HistoryNotice.CloudStored(St(kept: true)));
        Assert.False(HistoryNotice.CloudStored(St()));
        Assert.False(HistoryNotice.CloudStored(null));
    }

    [Fact]
    public void CloudLabel_SaysStoredAndLoading()
    {
        Assert.Equal("History: stored, loading", HistoryNotice.CloudLabel(St(stored: true), loading: true));
        Assert.Equal("History: stored, not loading", HistoryNotice.CloudLabel(St(kept: true), loading: false));
        Assert.Equal("History: not stored", HistoryNotice.CloudLabel(St(), loading: true));
        Assert.Equal("History: not stored", HistoryNotice.CloudLabel(null, loading: false));
    }

    [Fact]
    public void TheHistoryTexts_AreTheAcceptedOnes()
    {
        Assert.Equal("Only this conversation's members can download its history from the server. Messages stay encrypted, but the server sees who sent them and when.", HistoryNotice.KeepWarning(false));
        Assert.Equal("Anyone can read this channel's history: it uses the public default key.", HistoryNotice.KeepWarning(true));
        Assert.Equal("Only a conversation's members can download its stored history from the server. The messages stay encrypted, but the server sees who sent them and when. A channel that uses the public default key is readable by anyone. A direct message is deleted from the server once every app in it has saved it.", HistoryNotice.WhoCanReadSummary);
    }

    [Fact]
    public void KeepPrompt_RequestAddsTheAdminSentence_LeaseIsPlain_DefaultKeyWarns()
    {
        Assert.StartsWith("This sends a request to the admin", HistoryNotice.KeepPrompt(HistoryNotice.KeeperAction.Request, false));
        Assert.StartsWith("Only this conversation's members can download its history from the server. Messages stay encrypted, but the server sees who sent them and when.", HistoryNotice.KeepPrompt(HistoryNotice.KeeperAction.Lease, false));
        Assert.Contains("public default key", HistoryNotice.KeepPrompt(HistoryNotice.KeeperAction.Lease, true));
        Assert.Contains("public default key", HistoryNotice.KeepPrompt(HistoryNotice.KeeperAction.Request, true));
    }

    [Fact]
    public void ReleaseTexts_AreFixed()
    {
        Assert.Equal("If no one else keeps it, the history is deleted.", HistoryNotice.ReleasePrompt);
        Assert.Equal("Your keep on the server is released; if no one else keeps it, its history is deleted.", HistoryNotice.ChangeReleaseWarning);
        Assert.Equal("Save the channel to change history settings", HistoryNotice.SaveFirstText);
    }

    [Theory]
    [InlineData(ServicesErrors.Forbidden, "not approved")]
    [InlineData(ServicesErrors.Busy, "busy")]
    [InlineData(ServicesErrors.NotReady, "starting")]
    [InlineData("not-connected", "didn't answer")]
    [InlineData("http-404", "does not offer")]
    [InlineData("weird", "weird")]
    public void ErrorMessage_IsSpecific(string error, string contains) => Assert.Contains(contains, HistoryNotice.ErrorMessage(error));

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

    [Fact]
    public void ADmShowsItsOwnHistoryTexts_AChannelKeepsToday()
    {
        Assert.Equal("Held until delivered", HistoryNotice.StatusText(St(stored: true, mine: true), direct: true));
        Assert.Equal("Held until delivered · by the other person", HistoryNotice.StatusText(St(stored: true), direct: true));
        Assert.Equal("Stored", HistoryNotice.StatusText(St(stored: true, mine: true), direct: false));
        Assert.Equal("Stored · by another user", HistoryNotice.StatusText(St(stored: true), direct: false));

        var keeping = HistoryNotice.Keeper(St(stored: true, mine: true), ServicesAccess.Approved, connected: true);
        var notKeeping = HistoryNotice.Keeper(St(stored: true), ServicesAccess.Approved, connected: true);
        Assert.Equal("The server holds messages for offline users", HistoryNotice.KeeperNote(keeping, direct: true));
        Assert.Equal("Ask the server to hold messages for offline users", HistoryNotice.KeeperNote(notKeeping, direct: true));
        Assert.Equal("You keep this history on the server", HistoryNotice.KeeperNote(keeping, direct: false));
        Assert.Equal("Ask the server to store this history", HistoryNotice.KeeperNote(notKeeping, direct: false));

        Assert.Equal("The server holds a message only until every app in this conversation has saved it. Only the two of you can download it; it stays encrypted, but the server sees who sent it and when.", HistoryNotice.KeepWarning(false, direct: true));
        Assert.StartsWith("The server holds a message only until", HistoryNotice.KeepPrompt(HistoryNotice.KeeperAction.Lease, false, direct: true));
        Assert.Equal("If the other person does not keep it either, messages still waiting on the server are deleted.", HistoryNotice.ReleasePromptFor(direct: true));
        Assert.Equal("If no one else keeps it, the history is deleted.", HistoryNotice.ReleasePromptFor(direct: false));
        Assert.Equal("Only this conversation's members can download its history from the server. Messages stay encrypted, but the server sees who sent them and when.", HistoryNotice.KeepWarning(false, direct: false));
    }
}
