using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Notifications;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The notification row's states, the texts of docs/relay-services-plan.md §0 and §3, and the popup.</summary>
public class NotificationTextTests
{
    private static ChatNotificationState S(ChatNotificationAvailability a, bool mine = false, bool trustedOnly = false, string? request = null)
        => new(a, mine, trustedOnly, request, HistoryKept: a == ChatNotificationAvailability.Enabled);

    [Fact]
    public void Texts_AreTheDecidedOnes()
    {
        Assert.Equal("This channel uses a public key that anyone knows, so only approved users can get its notifications.", NotificationText.TrustedOnlyReason);
        Assert.Equal("This channel has no encryption, so the server does not keep its history or send its notifications.", NotificationText.KeylessReason);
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
    public void Unencrypted_DisablesTheSwitch_AndGivesTheReason()
    {
        var row = NotificationText.Row(S(ChatNotificationAvailability.Unencrypted));
        Assert.True(row.ShowSwitch);
        Assert.False(row.SwitchEnabled);
        Assert.False(row.SwitchOn);
        Assert.Equal(NotificationText.KeylessReason, row.Reason);
    }

    [Fact]
    public void Blocked_SaysHowToAllow()
        => Assert.Equal("Blocked in browser settings.", NotificationText.Row(S(ChatNotificationAvailability.Blocked)).Status);

    [Theory]
    [InlineData(null, "Ask the admin", "ask")]
    [InlineData(AccessRequestStates.Pending, null, "pending")]
    [InlineData(AccessRequestStates.Denied, "Ask again", "denied")]
    public void NeedsTrust_AsksTheAdmin_OrShowsPendingAndDenied(string? request, string? label, string name)
    {
        var row = NotificationText.Row(S(ChatNotificationAvailability.NeedsTrust, request: request));
        Assert.Equal(name, row.StateName);
        Assert.Equal(label, row.ActionLabel);
        Assert.Equal(label is null ? NotificationRowAction.None : NotificationRowAction.AskAdmin, row.Action);
    }

    [Fact]
    public void TrustedOnly_SaysWhy_ToEveryone()
    {
        foreach (var a in new[] { ChatNotificationAvailability.NeedsTrust, ChatNotificationAvailability.CanEnable, ChatNotificationAvailability.Enabled })
            Assert.Equal(NotificationText.TrustedOnlyReason, NotificationText.Row(S(a, trustedOnly: true)).Reason);
        Assert.Null(NotificationText.Row(S(ChatNotificationAvailability.CanEnable)).Reason);
    }

    [Fact]
    public void CanEnable_OffersToKeepHistoryAndNotify_ForAChannelAndADmAlike()
    {
        var row = NotificationText.Row(S(ChatNotificationAvailability.CanEnable));
        Assert.Equal(NotificationRowAction.Enable, row.Action);
        Assert.Equal("Keep history and notify", row.ActionLabel);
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
        var allow = NotificationText.Ask(new NotificationAsk("c", "Ops", NotificationAskAction.Allow));
        var ask = NotificationText.Ask(new NotificationAsk("c", "Ops", NotificationAskAction.AskAdmin, NotificationText.TrustedOnlyReason));
        Assert.Equal("Allow", allow.Allow);
        Assert.Equal("Ask the admin", ask.Allow);
        Assert.Contains("Ops", allow.Title);
    }

    [Theory]
    [InlineData("AA==", true)]
    [InlineData("", true)]
    [InlineData("AQ==", false)]
    [InlineData("AAECAwQFBgcICQoLDA0ODw==", false)]
    public void IsKeyless_IsNoEncryption(string psk, bool keyless)
        => Assert.Equal(keyless, NotificationText.IsKeyless(new ChannelConfig("Ops", psk)));
}
