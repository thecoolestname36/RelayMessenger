using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Each row of the plan's status table (docs/direct-delivery-plan.md, UI) and each text of the thread.</summary>
public class SendStatusTextTests
{
    private const DeliveryMode Direct = DeliveryMode.Direct;
    private const DeliveryMode Broadcast = DeliveryMode.Broadcast;

    [Theory]
    [InlineData(true, false, Receipt.None, SendStatus.Sending)]
    [InlineData(true, true, Receipt.None, SendStatus.Sending)]
    [InlineData(false, true, Receipt.None, SendStatus.Failed)]
    [InlineData(false, true, Receipt.Ignored, SendStatus.Failed)]
    [InlineData(false, false, Receipt.Ignored, SendStatus.NotReceived)]
    [InlineData(false, false, Receipt.NeedsKey, SendStatus.NotReceived)]
    [InlineData(false, false, Receipt.Unreadable, SendStatus.NotReceived)]
    [InlineData(false, false, Receipt.None, SendStatus.Delivered)]
    public void Of_WaitingBeatsFailedBeatsNotReceived(bool queued, bool failed, Receipt receipt, SendStatus expected)
        => Assert.Equal(expected, SendStatusText.Of(queued, failed, receipt));

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Of_AConfirmationBeatsQueuedAndFailed(bool queued, bool failed)
        => Assert.Equal(SendStatus.Confirmed, SendStatusText.Of(queued, failed, Receipt.Delivered));

    // ---- The status table: icon, words, name ----

    [Fact]
    public void AConfirmedDm_ShowsThePersonWithACheckAndDeliveredToRecipient_AndCannotBeResent()
    {
        Assert.Equal("bi-person-check-fill", SendStatusText.Icon(SendStatus.Confirmed));
        Assert.Equal("Delivered to recipient", SendStatusText.Title(SendStatus.Confirmed, true, Direct));
        Assert.False(SendStatusText.IsFailure(SendStatus.Confirmed));
        Assert.False(SendStatusText.CanResend(SendStatus.Confirmed));
        Assert.Equal(["Alice's device has this message.", "Sent Direct"], SendStatusText.Lines(SendStatus.Confirmed, true, Direct, "Alice"));
        Assert.Equal(["Alice's device has this message.", "Sent as Broadcast"], SendStatusText.Lines(SendStatus.Confirmed, true, Broadcast, "Alice"));
    }

    [Theory]
    [InlineData(Direct, "direct")]
    [InlineData(Broadcast, "broadcast")]
    public void ARelayedDm_ShowsTheCheckCloudAndRelayedNotConfirmed_InEitherMode(DeliveryMode mode, string dataMode)
    {
        Assert.Equal("bi-cloud-check-fill", SendStatusText.Icon(SendStatus.Delivered));
        Assert.Equal("Relayed, not confirmed by recipient", SendStatusText.Title(SendStatus.Delivered, true, mode));
        Assert.Equal(dataMode, SendStatusText.DataMode(true, mode));
        Assert.Equal(mode == Direct ? "Sent Direct" : "Sent as Broadcast", SendStatusText.SentName(mode));
    }

    [Fact]
    public void ARefusedText_ShowsTheFailedIconAndNotReceived()
    {
        Assert.Equal("bi-exclamation-circle-fill conv-status-failed", SendStatusText.Icon(SendStatus.NotReceived));
        Assert.Equal("Not received", SendStatusText.Title(SendStatus.NotReceived, true, Broadcast));
        Assert.True(SendStatusText.IsFailure(SendStatus.NotReceived));
        Assert.True(SendStatusText.CanResend(SendStatus.NotReceived));
    }

    [Theory]
    [InlineData(Direct)]
    [InlineData(Broadcast)]
    public void AWaitingDm_KeepsTheQueuedIconAndSending_InEitherMode(DeliveryMode mode)
    {
        Assert.Equal("bi-cloud-arrow-up conv-status-queued", SendStatusText.Icon(SendStatus.Sending));
        Assert.Equal("Sending...", SendStatusText.Title(SendStatus.Sending, true, mode));
    }

    [Fact]
    public void AFailedDm_SaysFailedToDeliverWhenDirect_AndTodaysWordsWhenBroadcast()
    {
        Assert.Equal("bi-exclamation-circle-fill conv-status-failed", SendStatusText.Icon(SendStatus.Failed));
        Assert.Equal("Failed to deliver", SendStatusText.Title(SendStatus.Failed, true, Direct));
        Assert.Equal("Failed to deliver to mesh", SendStatusText.Title(SendStatus.Failed, true, Broadcast));
    }

    [Fact]
    public void AChannelMessage_NeverSaysDeliveredToRecipient_AndHasNoMode()
    {
        // A channel message has no receipt, so it is only ever relayed, queued or failed.
        var status = SendStatusText.Of(queued: false, failed: false, Receipt.None);
        Assert.Equal("bi-cloud-check-fill", SendStatusText.Icon(status));
        Assert.Equal("Delivered to mesh", SendStatusText.Title(status, false));
        Assert.Equal("Failed to deliver to mesh", SendStatusText.Title(SendStatus.Failed, false, Direct));
        Assert.Null(SendStatusText.DataMode(false, Broadcast));
        Assert.Equal(["The relay has this message and passed it on."], SendStatusText.Lines(status, false));
    }

    // ---- The dialog ----

    [Fact]
    public void TheDialogOfARelayedDm_EndsWithHowItWent()
    {
        var lines = SendStatusText.Lines(SendStatus.Delivered, true, Direct);
        Assert.Equal("The relay has this message. Whether the recipient got it is not known.", lines[0]);
        Assert.Equal("Sent Direct", lines[^1]);
        Assert.Equal("Sent as Broadcast", SendStatusText.Lines(SendStatus.Delivered, true, Broadcast)[^1]);
    }

    [Fact]
    public void TheDialogOfARefusal_GivesTheReasonOfThatRefusal_AndOffersDirectOnlyForADroppedText()
    {
        Assert.Equal(["Alice does not have your key yet."],
            SendStatusText.Lines(SendStatus.NotReceived, true, Direct, "Alice", ownSwitchOff: true, receipt: Receipt.NeedsKey));
        Assert.Equal(["Alice could not read this message."],
            SendStatusText.Lines(SendStatus.NotReceived, true, Direct, "Alice", ownSwitchOff: true, receipt: Receipt.Unreadable));
        Assert.Equal(["Alice's app uses Direct and dropped this message.", "Turn Direct on to reach their app."],
            SendStatusText.Lines(SendStatus.NotReceived, true, Broadcast, "Alice", ownSwitchOff: true, receipt: Receipt.Ignored));
    }

    [Fact]
    public void TheDialogOfANotReceivedText_NamesThePersonAndAsksToTurnDirectOnWhileTheSwitchIsOff()
    {
        Assert.Equal(["Alice's app uses Direct and dropped this message.", "Turn Direct on to reach their app."],
            SendStatusText.Lines(SendStatus.NotReceived, true, Broadcast, "Alice", ownSwitchOff: true));
        Assert.Equal(["Alice's app uses Direct and dropped this message."],
            SendStatusText.Lines(SendStatus.NotReceived, true, Broadcast, "Alice", ownSwitchOff: false));
    }

    [Fact]
    public void ATextOver200BytesThatWouldGoAsBroadcast_CannotBeResent_AndTheDialogSaysWhy()
    {
        var text = new string('x', 201);
        Assert.True(SendStatusText.TooLongForBroadcast(text, Broadcast));
        Assert.False(SendStatusText.TooLongForBroadcast(text, Direct));
        Assert.False(SendStatusText.TooLongForBroadcast(new string('x', 200), Broadcast));
        Assert.False(SendStatusText.CanResend(SendStatus.Failed, tooLong: true));
        Assert.True(SendStatusText.CanResend(SendStatus.Failed));

        var lines = SendStatusText.Lines(SendStatus.Failed, true, Direct, "Alice", ownSwitchOff: true, tooLong: true);
        Assert.Equal("This message is too long for Broadcast (200 bytes). Turn Direct on to send it again.", lines[^1]);
        Assert.DoesNotContain("Turn Direct on to reach their app.", SendStatusText.Lines(SendStatus.NotReceived, true, Broadcast, "Alice", true, true, Receipt.Ignored));
    }

    [Fact]
    public void TheTooLongLimit_CountsBytesNotCharacters()
        => Assert.True(SendStatusText.TooLongForBroadcast(new string('é', 101), Broadcast)); // 202 bytes

    [Theory]
    [InlineData(SendStatus.Sending, false)]
    [InlineData(SendStatus.Delivered, false)]
    [InlineData(SendStatus.Confirmed, false)]
    [InlineData(SendStatus.Failed, true)]
    [InlineData(SendStatus.NotReceived, true)]
    public void OnlyAFailedOrNotReceivedMessage_CanBeResent(SendStatus status, bool canResend)
        => Assert.Equal(canResend, SendStatusText.CanResend(status));

    // ---- Composer, request, header ----

    [Fact]
    public void ThePlaceholder_IsTheSameInADmAndAChannel()
        => Assert.Equal("Type a message", ThreadText.Placeholder);

    [Theory]
    [InlineData(true, Direct, 2000)]
    [InlineData(true, Broadcast, 200)]
    [InlineData(false, Broadcast, 200)]
    [InlineData(false, Direct, 200)]
    public void TheLimit_FollowsTheModeOfADm_AndIs200InAChannel(bool dm, DeliveryMode mode, int bytes)
        => Assert.Equal(bytes, ThreadText.Limit(dm, mode));

    [Fact]
    public void ARequestsLine_NamesTheSender()
        => Assert.Equal("Sam Field is not in your conversations yet.", ThreadText.RequestNote("Sam Field"));

    [Theory]
    [InlineData(Direct, "", "Direct message settings · Direct")]
    [InlineData(Broadcast, " · Stored on the server", "Direct message settings · Broadcast · Stored on the server")]
    public void TheSettingsPill_GainsTheMode(DeliveryMode mode, string more, string label)
        => Assert.Equal(label, ThreadText.DirectPillLabel(mode, more));

    [Fact]
    public void TheJoinDialog_ReadsBothKindsOfLink()
    {
        Assert.Contains("channel or contact link", ThreadText.JoinPrompt);
        Assert.Contains("meshtastic.org/e/#", ThreadText.JoinPrompt);
        Assert.DoesNotContain("channel", ThreadText.JoinLabel, StringComparison.OrdinalIgnoreCase);
    }
}
