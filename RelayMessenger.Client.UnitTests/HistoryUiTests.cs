using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Services;
using RelayMessenger.Shared;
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

        Assert.Equal([1u], nodes.GetNodesOnChannel("LongFast").Select(n => n.Id));
        Assert.Equal(3, nodes.GetNodes().Count); // the Nodes tab still has everyone
    }

    [Fact]
    public void NodesOnChannel_NewerOtherChannelReport_DoesNotHidePrimaryOne()
    {
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        nodes.UpdateLocalNodeList(Node(1, 45, Now), "LongFast");
        nodes.UpdateLocalNodeList(Node(1, 50, Now.AddMinutes(5)), "Other");

        Assert.Equal(45, Assert.Single(nodes.GetNodesOnChannel("LongFast")).Latitude);
    }

    [Fact]
    public void NodesOnChannel_IsLastWriteWins()
    {
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        nodes.UpdateLocalNodeList(Node(1, 46, Now.AddMinutes(1)), "LongFast");
        nodes.UpdateLocalNodeList(Node(1, 45, Now), "LongFast"); // older, arrives late (history)

        Assert.Equal(46, Assert.Single(nodes.GetNodesOnChannel("LongFast")).Latitude);
    }

    [Fact]
    public void NodesOnChannel_OwnNodeAlwaysIncluded()
    {
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        nodes.UpdateLocalNodeList(Node(9, 45, Now), "Other");

        Assert.Empty(nodes.GetNodesOnChannel("LongFast"));
        Assert.Equal([9u], nodes.GetNodesOnChannel("LongFast", alwaysNode: 9).Select(n => n.Id));
    }

    [Fact]
    public void NodesOnChannel_UsesKnownLongName()
    {
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        nodes.UpdateLocalNodeList(Node(1, 45, Now), "LongFast");
        nodes.UpdateUser(new MeshUser(1, "Alice", "AL", null, "", Now));

        Assert.Equal("Alice", Assert.Single(nodes.GetNodesOnChannel("LongFast")).Name);
    }

    // ---- MapOverlayBuilder: primary channel filter ----

    private static MeshWaypoint Wp(uint id, string? channel) => new(id, 1, 45, -93, "w" + id, "", 0, null, Now, 0, channel);

    [Fact]
    public void Waypoints_OnlyPrimaryChannelShown()
    {
        var p = MapOverlayBuilder.Build(new MapOverlaySettings(), [], [], [Wp(1, "LongFast"), Wp(2, "Other"), Wp(3, null)],
            id => $"n{id}", Now, primaryChannel: "LongFast");

        Assert.Equal([1u], p.Waypoints.Select(w => w.Id));
    }

    [Fact]
    public void Waypoints_NoPrimaryGiven_NoFilter()
    {
        var p = MapOverlayBuilder.Build(new MapOverlaySettings(), [], [], [Wp(1, "LongFast"), Wp(3, null)], id => $"n{id}", Now);

        Assert.Equal(2, p.Waypoints.Count);
    }

    [Fact]
    public void OnPrimaryChannel_DirectMessageIsNeverPrimary()
    {
        Assert.False(MapOverlayBuilder.OnPrimaryChannel(null, "LongFast"));
        Assert.True(MapOverlayBuilder.OnPrimaryChannel("LongFast", "LongFast"));
        Assert.False(MapOverlayBuilder.OnPrimaryChannel("Other", "LongFast"));
    }

    // ---- HistoryNotice ----

    [Fact]
    public void Text_ByStatus()
    {
        Assert.Equal("Stored on relay · kept by the relay admin", HistoryNotice.Text(new ConversationStatus("c", true, true, 0, null)));
        Assert.Equal("Stored on relay", HistoryNotice.Text(new ConversationStatus("c", true, false, 0, null)));
        Assert.Equal("Not stored on relay", HistoryNotice.Text(new ConversationStatus("c", false, false, 0, null)));
        Assert.Equal("Not stored on relay", HistoryNotice.Text(null));
    }

    [Fact]
    public void Warning_OnlyWhenStored_AndDefaultKeyIsStronger()
    {
        var stored = new ConversationStatus("c", true, true, 0, null);
        Assert.Null(HistoryNotice.Warning(null, false));
        Assert.Contains("Anyone who knows this conversation", HistoryNotice.Warning(stored, false));
        Assert.Contains("public default key", HistoryNotice.Warning(stored, true));
    }

    [Theory]
    [InlineData("AQ==", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("not base64!", false)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAA==", false)]
    public void IsDefaultKey(string? psk, bool expected) => Assert.Equal(expected, HistoryNotice.IsDefaultKey(psk));

    [Fact]
    public void ErrorText_ShowsRetryableFailuresOnly()
    {
        Assert.Null(HistoryNotice.ErrorText(null));
        Assert.Null(HistoryNotice.ErrorText(new HistoryFetchResult(true, 3, false, null)));
        Assert.Null(HistoryNotice.ErrorText(new HistoryFetchResult(false, 0, false, "no-conversation")));
        Assert.Null(HistoryNotice.ErrorText(new HistoryFetchResult(false, 0, false, "unknown-op")));
        Assert.Null(HistoryNotice.ErrorText(new HistoryFetchResult(false, 0, false, "not-connected")));
        Assert.Null(HistoryNotice.ErrorText(new HistoryFetchResult(true, 0, false, null))); // stored but empty, or not stored: no error
        Assert.Equal("Couldn't load history (timeout). Tap to retry.", HistoryNotice.ErrorText(new HistoryFetchResult(false, 0, false, "timeout")));
        Assert.NotNull(HistoryNotice.ErrorText(new HistoryFetchResult(false, 0, false, "busy")));
    }

    [Theory]
    [InlineData(true, 0, true)]
    [InlineData(true, 2, false)] // unread badge wins
    [InlineData(false, 0, false)]
    public void ActivityDot_NeverWithUnreadBadge(bool activity, int unread, bool expected)
        => Assert.Equal(expected, HistoryNotice.ShowActivityDot(activity, unread));

    [Fact]
    public void SummaryRefresh_ThrottledTo30Seconds()
    {
        Assert.True(HistoryNotice.ShouldRefreshSummary(null, Now));
        Assert.False(HistoryNotice.ShouldRefreshSummary(Now, Now.AddSeconds(29)));
        Assert.True(HistoryNotice.ShouldRefreshSummary(Now, Now.AddSeconds(30)));
    }

    [Fact]
    public void ConversationLabel_ChannelAndDm()
    {
        Assert.Equal("LongFast", HistoryNotice.ConversationLabel(ConversationId.Channel("LongFast", 8).ToString()));
        Assert.Equal("DM !00000001 / !00000002", HistoryNotice.ConversationLabel(ConversationId.Direct(2, 1).ToString()));
        Assert.Equal("junk", HistoryNotice.ConversationLabel("junk"));
    }

    [Fact]
    public void AccessText() => Assert.Equal(["Admin", "Anonymous", "Approved"],
        new[] { RelayAccess.Admin, RelayAccess.Anonymous, RelayAccess.Approved }.Select(HistoryNotice.AccessText));

    // ---- Phase 2a: toggle, errors, key check ----

    private static ConversationStatus St(bool stored = false, bool kept = false, bool mine = false, string? request = null)
        => new("c", stored || kept || mine, kept, 0, null, mine, request);

    [Fact]
    public void Toggle_NotStored_TurnOnDependsOnAccess()
    {
        var anon = HistoryNotice.Toggle(null, RelayAccess.Anonymous);
        Assert.Equal(("Not stored on the relay", false, true, HistoryNotice.ToggleAction.Request), (anon.Text, anon.On, anon.Enabled, anon.TurnOn));
        Assert.Equal(HistoryNotice.ToggleAction.Lease, HistoryNotice.Toggle(St(), RelayAccess.Approved).TurnOn);
        Assert.Equal(HistoryNotice.ToggleAction.Lease, HistoryNotice.Toggle(St(), RelayAccess.Admin).TurnOn);
    }

    [Fact]
    public void Toggle_KeptByAdmin_IsOnAndDisabled_EvenForAdmin()
    {
        var t = HistoryNotice.Toggle(St(kept: true), RelayAccess.Admin);
        Assert.Equal(("Stored · kept by the relay admin", true, false, HistoryNotice.ToggleAction.None), (t.Text, t.On, t.Enabled, t.TurnOn));
    }

    [Fact]
    public void Toggle_StoredByMe_IsOn_AndMineBeatsOthers()
    {
        var t = HistoryNotice.Toggle(St(stored: true, mine: true), RelayAccess.Approved);
        Assert.Equal(("Stored", true, true), (t.Text, t.On, t.Enabled));
    }

    [Fact]
    public void Toggle_StoredByOthers_IsOff_AndStillAskable()
    {
        var approved = HistoryNotice.Toggle(St(stored: true), RelayAccess.Approved);
        Assert.Equal(("Stored · by another user", false, true, HistoryNotice.ToggleAction.Lease), (approved.Text, approved.On, approved.Enabled, approved.TurnOn));
        Assert.Equal(HistoryNotice.ToggleAction.Request, HistoryNotice.Toggle(St(stored: true), RelayAccess.Anonymous).TurnOn);
    }

    [Fact]
    public void Toggle_PendingWaits_DeniedCanAskAgain()
    {
        var pending = HistoryNotice.Toggle(St(request: RelayRequestStates.Pending), RelayAccess.Anonymous);
        Assert.Equal(("Waiting for relay admin approval", false, HistoryNotice.ToggleAction.None), (pending.Text, pending.Enabled, pending.TurnOn));
        var denied = HistoryNotice.Toggle(St(request: RelayRequestStates.Denied), RelayAccess.Anonymous);
        Assert.StartsWith("Not approved by the relay admin", denied.Text);
        Assert.True(denied.Enabled);
        Assert.False(denied.On);
        Assert.Equal(HistoryNotice.ToggleAction.Request, denied.TurnOn);
    }

    [Fact]
    public void KeepPrompt_ExplainsTheRequest_AndTheDefaultKeyWarning()
    {
        Assert.StartsWith("This sends a request to the relay admin", HistoryNotice.KeepPrompt(HistoryNotice.ToggleAction.Request, false));
        Assert.StartsWith("Anyone who knows this conversation", HistoryNotice.KeepPrompt(HistoryNotice.ToggleAction.Lease, false));
        Assert.Contains("public default key", HistoryNotice.KeepPrompt(HistoryNotice.ToggleAction.Lease, true));
    }

    [Theory]
    [InlineData(RelayErrors.Forbidden, "not approved")]
    [InlineData(RelayErrors.Busy, "busy")]
    [InlineData("timeout", "in time")]
    [InlineData("not-connected", "Not connected")]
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
}

public class SendStatusTextTests
{
    [Theory]
    [InlineData(true, false, SendStatus.Queued, "Queued", false)]
    [InlineData(false, true, SendStatus.Failed, "Not sent", true)]
    [InlineData(false, false, SendStatus.Sent, "Sent", false)]
    public void StatusDialog_TitleAndResend_AsInTheAndroidApp(bool queued, bool failed, SendStatus status, string title, bool canResend)
    {
        Assert.Equal(status, SendStatusText.Of(queued, failed));
        Assert.Equal(title, SendStatusText.Title(status));
        Assert.False(string.IsNullOrWhiteSpace(SendStatusText.Text(status)));
        Assert.Equal(canResend, SendStatusText.CanResend(status));
    }
}
