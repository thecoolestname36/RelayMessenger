using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Notifications;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The notification row's states, the texts of docs/relay-services-plan.md §0 and §3, and the popup.</summary>
public class NotificationTextTests
{
    private static ChatNotificationState S(ChatNotificationAvailability a, bool mine = false, bool trustedOnly = false, string? request = null, bool notice = false, bool canStop = false)
        => new(a, mine, trustedOnly, request, HistoryKept: a == ChatNotificationAvailability.Enabled, ShowsKeyNotice: notice, CanStopForEveryone: canStop);

    [Fact]
    public void Texts_AreTheDecidedOnes()
    {
        Assert.Equal("Notifications store this channel's key on the server, so the channel is no longer end-to-end encrypted.", NotificationText.KeyNotice);
        Assert.Equal("This channel uses a public key that anyone knows, so only approved users can get its notifications.", NotificationText.TrustedOnlyReason);
        Assert.Equal("This channel has no encryption, so the server does not keep its history or send its notifications.", NotificationText.KeylessReason);
        Assert.Equal("Relay Services offline", NotificationText.Offline);
        Assert.Equal("Waiting for their node info", NotificationText.WaitingForNodeInfo);
    }

    [Fact]
    public void Hidden_IsNotShown() => Assert.False(NotificationText.Row(S(ChatNotificationAvailability.Hidden), false).Visible);

    [Fact]
    public void Offline_SaysRelayServicesOffline_WithNoActions()
    {
        var row = NotificationText.Row(S(ChatNotificationAvailability.Offline), false);
        Assert.Equal(NotificationText.Offline, row.Status);
        Assert.Equal(NotificationRowAction.None, row.Action);
        Assert.False(row.ShowSwitch);
    }

    [Fact]
    public void Unencrypted_DisablesTheSwitch_AndGivesTheReason()
    {
        var row = NotificationText.Row(S(ChatNotificationAvailability.Unencrypted), false);
        Assert.True(row.ShowSwitch);
        Assert.False(row.SwitchEnabled);
        Assert.False(row.SwitchOn);
        Assert.Equal(NotificationText.KeylessReason, row.Reason);
        Assert.Null(row.Notice);
    }

    [Fact]
    public void Blocked_SaysHowToAllow()
        => Assert.Equal("Blocked in browser settings.", NotificationText.Row(S(ChatNotificationAvailability.Blocked), false).Status);

    [Theory]
    [InlineData(null, "Ask the admin", "ask")]
    [InlineData(AccessRequestStates.Pending, null, "pending")]
    [InlineData(AccessRequestStates.Denied, "Ask again", "denied")]
    public void NeedsTrust_AsksTheAdmin_OrShowsPendingAndDenied(string? request, string? label, string name)
    {
        var row = NotificationText.Row(S(ChatNotificationAvailability.NeedsTrust, request: request), false);
        Assert.Equal(name, row.StateName);
        Assert.Equal(label, row.ActionLabel);
        Assert.Equal(label is null ? NotificationRowAction.None : NotificationRowAction.AskAdmin, row.Action);
    }

    [Fact]
    public void TrustedOnly_SaysWhy_ToEveryone()
    {
        foreach (var a in new[] { ChatNotificationAvailability.NeedsTrust, ChatNotificationAvailability.CanEnable, ChatNotificationAvailability.Enabled })
            Assert.Equal(NotificationText.TrustedOnlyReason, NotificationText.Row(S(a, trustedOnly: true), false).Reason);
        Assert.Null(NotificationText.Row(S(ChatNotificationAvailability.CanEnable), false).Reason);
    }

    [Fact]
    public void KeyNotice_ShowsOnAChannel_NeverOnADirectMessage()
    {
        Assert.Equal(NotificationText.KeyNotice, NotificationText.Row(S(ChatNotificationAvailability.CanEnable, notice: true), false).Notice);
        Assert.Equal(NotificationText.KeyNotice, NotificationText.Row(S(ChatNotificationAvailability.Enabled, mine: true, notice: true), false).Notice);
        Assert.Null(NotificationText.Row(S(ChatNotificationAvailability.CanEnable, notice: true), true).Notice);
        Assert.Null(NotificationText.Row(S(ChatNotificationAvailability.CanEnable), false).Notice);
    }

    [Fact]
    public void CanEnable_OffersEnable_AndADmSaysItKeepsHistory()
    {
        Assert.Equal(NotificationRowAction.Enable, NotificationText.Row(S(ChatNotificationAvailability.CanEnable), false).Action);
        Assert.Contains("history", NotificationText.Row(S(ChatNotificationAvailability.CanEnable), true).ActionLabel);
    }

    [Theory]
    [InlineData(true, "on", true)]
    [InlineData(false, "muted", false)]
    public void Enabled_ShowsMySwitch(bool mine, string name, bool on)
    {
        var row = NotificationText.Row(S(ChatNotificationAvailability.Enabled, mine: mine, canStop: true), false);
        Assert.True(row.ShowSwitch);
        Assert.True(row.SwitchEnabled);
        Assert.Equal(on, row.SwitchOn);
        Assert.Equal(name, row.StateName);
        Assert.True(row.CanStopForEveryone); // a channel: stopped for everyone, by a user who may
        Assert.False(NotificationText.Row(S(ChatNotificationAvailability.Enabled, mine: mine), false).CanStopForEveryone); // not offered to a member who is not approved: the server would refuse
        Assert.False(NotificationText.Row(S(ChatNotificationAvailability.Enabled, mine: mine, canStop: true), true).CanStopForEveryone); // a DM: its History switch does it
    }

    [Fact]
    public void ANameTaken409_SaysToRename()
    {
        var text = NotificationText.Error(new ServicesResult(409, ServicesErrors.NameTaken), "Ops");
        Assert.Equal("A channel named Ops is already keeping history on this server. Rename your channel (everyone in it, radios included, needs the new name) to keep its history.", text);
    }

    [Fact]
    public void Errors_AreWordedByCode()
    {
        Assert.Null(NotificationText.Error(new ServicesResult(204)));
        Assert.Equal(NotificationText.Offline, NotificationText.Error(new ServicesResult(0)));
        Assert.Equal(NotificationText.KeylessReason, NotificationText.Error(new ServicesResult(409, ServicesErrors.Keyless)));
        Assert.Equal("Not allowed.", NotificationText.Error(new ServicesResult(403, ServicesErrors.Forbidden)));
        Assert.Contains("already approved, with another key", NotificationText.Error(new ServicesResult(409, ServicesErrors.NodeBound)));
        Assert.NotNull(NotificationText.Error(new ServicesResult(500)));
    }

    [Fact]
    public void Popup_AllowOrAskTheAdmin()
    {
        var allow = NotificationText.Ask(new NotificationAsk("c", "Ops", NotificationAskAction.Allow, true));
        var ask = NotificationText.Ask(new NotificationAsk("c", "Ops", NotificationAskAction.AskAdmin, false, NotificationText.TrustedOnlyReason));
        Assert.Equal("Allow", allow.Allow);
        Assert.Equal("Ask the admin", ask.Allow);
        Assert.Contains("Ops", allow.Title);
    }

    [Fact]
    public void Ids_AreKeyedConversationIds()
    {
        var channel = new ChannelConfig("Ops", "AQ==");
        Assert.True(KeyedConversationId.TryParse(NotificationText.ChannelId(channel), out var id));
        Assert.Equal("Ops", id.ChannelName);
        Assert.Equal("dm:00000001:00000002", NotificationText.DirectId(2, 1));
    }

    [Theory]
    [InlineData("AA==", true)]
    [InlineData("", true)]
    [InlineData("AQ==", false)]
    [InlineData("AAECAwQFBgcICQoLDA0ODw==", false)]
    public void IsKeyless_IsNoEncryption(string psk, bool keyless)
        => Assert.Equal(keyless, NotificationText.IsKeyless(new ChannelConfig("Ops", psk)));
}
