using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Notifications;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The notification row's states, the popup, and the words about approvals.</summary>
public class NotificationTextTests
{
    private static ChatNotificationState S(ChatNotificationAvailability a, bool mine = false, ApprovalState approval = ApprovalState.None)
        => new(a, mine, approval);

    [Fact]
    public void Texts_AreTheDecidedOnes()
    {
        Assert.Equal("Relay Services offline", NotificationText.Offline);
        Assert.Equal("Waiting for their node info", NotificationText.WaitingForNodeInfo);
        Assert.Equal("Waiting for this node's NODEINFO (public key).", NotificationText.WaitingForPublicKey);
    }

    [Fact]
    public void Hidden_IsNotShown() => Assert.False(NotificationText.Row(S(ChatNotificationAvailability.Hidden)).Visible);

    [Fact]
    public void Offline_SaysRelayServicesOffline_WithNoActions()
    {
        var row = NotificationText.Row(S(ChatNotificationAvailability.Offline));
        Assert.Equal(NotificationText.Offline, row.Status);
        Assert.Equal(NotificationRowAction.None, row.Action);
        Assert.False(row.ShowSwitch);
    }

    [Fact]
    public void Blocked_SaysHowToAllow()
        => Assert.Equal("Blocked in browser settings.", NotificationText.Row(S(ChatNotificationAvailability.Blocked)).Status);

    [Theory]
    [InlineData(ApprovalState.None, false, "Ask the admin", "ask")]
    [InlineData(ApprovalState.Unknown, false, "Ask the admin", "ask")]
    [InlineData(ApprovalState.Pending, false, null, "pending")]
    [InlineData(ApprovalState.Denied, false, "Ask again", "denied")]
    [InlineData(ApprovalState.None, true, "Approve", "ask")]
    [InlineData(ApprovalState.Denied, true, "Approve", "denied")]
    public void NeedsApproval_AsksTheAdmin_OrShowsPendingAndDenied(ApprovalState approval, bool admin, string? label, string name)
    {
        var row = NotificationText.Row(S(ChatNotificationAvailability.NeedsApproval, approval: approval), admin);
        Assert.Equal(name, row.StateName);
        Assert.Equal(label, row.ActionLabel);
        Assert.Equal(label is null ? NotificationRowAction.None : NotificationRowAction.AskAdmin, row.Action);
        Assert.False(row.ShowSwitch);
    }

    [Theory]
    [InlineData(true, "on", true)]
    [InlineData(false, "muted", false)]
    public void Enabled_ShowsMySwitch(bool mine, string name, bool on)
    {
        var row = NotificationText.Row(S(ChatNotificationAvailability.Enabled, mine: mine));
        Assert.True(row.ShowSwitch);
        Assert.True(row.SwitchEnabled);
        Assert.Equal(on, row.SwitchOn);
        Assert.Equal(name, row.StateName);
    }

    [Fact]
    public void SwitchedOn_ButTheBrowserWasNeverAsked_IsNotOn()
    {
        var row = NotificationText.Row(S(ChatNotificationAvailability.Enabled, mine: true) with { NeedsPermission = true });
        Assert.Equal("allow", row.StateName);
        Assert.Equal("Not allowed in this browser yet", row.Status);
        Assert.NotEqual("green", row.Color);
        Assert.True(row.ShowSwitch);
        Assert.True(row.SwitchOn); // the switch is mine, and it is on
    }

    [Fact]
    public void ARefusal_IsWordedByItsCode()
    {
        string Words(int status, string? code, string? other = null) => ApprovalText.Refusal(new ServicesResult(status, code), other);

        Assert.Equal(NotificationText.Offline, Words(0, null));
        Assert.Contains("the channel Ridge", Words(409, ServicesErrors.SideTaken, "Ridge"));
        Assert.Contains("another channel", Words(409, ServicesErrors.SideTaken));
        Assert.Contains("a new channel with another name", Words(409, ServicesErrors.NameTaken)); // a channel cannot be renamed
        Assert.Contains("Try again", Words(503, ServicesErrors.NotReady));
        Assert.Contains("waiting", Words(429, ServicesErrors.Busy));
        Assert.Contains("not allowed", Words(403, ServicesErrors.Forbidden));
        Assert.Equal(ApprovalText.Changed, Words(409, ServicesErrors.Changed));
        Assert.NotEmpty(Words(500, null));
    }

    [Fact]
    public void Popup_AllowOrAskTheAdmin()
    {
        var allow = NotificationText.Ask(new NotificationAsk("c", "Ops", NotificationAskAction.Allow));
        var ask = NotificationText.Ask(new NotificationAsk("c", "Ops", NotificationAskAction.AskAdmin));
        Assert.Equal("Allow", allow.Allow);
        Assert.Equal("Ask the admin", ask.Allow);
        Assert.Contains("Ops", allow.Title);
        Assert.Equal("Approve", NotificationText.Ask(new NotificationAsk("c", "Ops", NotificationAskAction.AskAdmin), admin: true).Allow);
    }

    [Fact]
    public void AnUnknownDirectChannel_IsNamedByWhatIsApproved_ElseByAnotherRequest_AndTheWordsSayWhich()
    {
        string direct = "dc:" + new string('a', 64), other = "dc:" + new string('b', 64);
        string OnAir(string name) => KeyedConversationId.Channel(name, 7, new string('c', 64)).ToString();
        string[] alone = [direct], hikers = [direct, OnAir("Hikers")], elsewhere = [other, OnAir("Elsewhere")];

        Assert.Equal("Id aaaaaaaa…, the server does not know its name", ApprovalText.UnknownName(direct, [elsewhere], [alone, elsewhere]));
        Assert.Equal("Id aaaaaaaa…. Another request calls it Hikers: only its members can check that.", ApprovalText.UnknownName(direct, [elsewhere], [alone, hikers]));
        Assert.Equal("Id aaaaaaaa…, approved on the air as Hikers", ApprovalText.UnknownName(direct, [hikers, hikers], [alone, [direct, OnAir("Mallory")]]));
    }
}
