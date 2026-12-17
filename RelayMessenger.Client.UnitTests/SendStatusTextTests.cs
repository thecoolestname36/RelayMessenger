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
    [InlineData(true, false, false, SendStatus.Sending)]
    [InlineData(true, true, true, SendStatus.Sending)]
    [InlineData(false, true, false, SendStatus.Failed)]
    [InlineData(false, true, true, SendStatus.Failed)]
    [InlineData(false, false, true, SendStatus.NotReceived)]
    [InlineData(false, false, false, SendStatus.Delivered)]
    public void Of_WaitingBeatsFailedBeatsNotReceived(bool queued, bool failed, bool notReceived, SendStatus expected)
        => Assert.Equal(expected, SendStatusText.Of(queued, failed, notReceived));

    // ---- The status table: icon, words, name ----

    [Fact]
    public void ADirectMessageTheRelayHas_ShowsTheDirectCloudAndSaysSentDirect()
    {
        Assert.Equal(Direct, SendStatusText.CloudMode(SendStatus.Delivered, dm: true, Direct));
        Assert.Equal("Sent Direct", SendStatusText.SentName(Direct));
        Assert.Equal("Relayed, not confirmed by recipient", SendStatusText.Title(SendStatus.Delivered, true, Direct));
        Assert.Equal("direct", SendStatusText.DataMode(true, Direct));
    }

    [Fact]
    public void ABroadcastMessageTheRelayHas_ShowsTheBroadcastCloudAndSaysSentAsBroadcast()
    {
        Assert.Equal(Broadcast, SendStatusText.CloudMode(SendStatus.Delivered, dm: true, Broadcast));
        Assert.Equal("Sent as Broadcast", SendStatusText.SentName(Broadcast));
        Assert.Equal("Relayed, not confirmed by recipient", SendStatusText.Title(SendStatus.Delivered, true, Broadcast));
        Assert.Equal("broadcast", SendStatusText.DataMode(true, Broadcast));
    }

    [Fact]
    public void ADroppedBroadcastText_ShowsTheFailedIconAndNotReceived()
    {
        Assert.Null(SendStatusText.CloudMode(SendStatus.NotReceived, true, Broadcast));
        Assert.Equal("bi-exclamation-circle-fill conv-status-failed", SendStatusText.Icon(SendStatus.NotReceived));
        Assert.Equal("Not received", SendStatusText.Title(SendStatus.NotReceived, true, Broadcast));
        Assert.True(SendStatusText.IsFailure(SendStatus.NotReceived));
    }

    [Theory]
    [InlineData(Direct)]
    [InlineData(Broadcast)]
    public void AWaitingDm_KeepsTheQueuedIconAndSending_InEitherMode(DeliveryMode mode)
    {
        Assert.Null(SendStatusText.CloudMode(SendStatus.Sending, true, mode));
        Assert.Equal("bi-cloud-arrow-up conv-status-queued", SendStatusText.Icon(SendStatus.Sending));
        Assert.Equal("Sending...", SendStatusText.Title(SendStatus.Sending, true, mode));
    }

    [Fact]
    public void AFailedDm_SaysFailedToDeliverWhenDirect_AndTodaysWordsWhenBroadcast()
    {
        Assert.Null(SendStatusText.CloudMode(SendStatus.Failed, true, Direct));
        Assert.Equal("bi-exclamation-circle-fill conv-status-failed", SendStatusText.Icon(SendStatus.Failed));
        Assert.Equal("Failed to deliver", SendStatusText.Title(SendStatus.Failed, true, Direct));
        Assert.Equal("Failed to deliver to mesh", SendStatusText.Title(SendStatus.Failed, true, Broadcast));
    }

    [Fact]
    public void AChannelMessage_KeepsItsCheckCloudItsWordsAndNoMode()
    {
        Assert.Null(SendStatusText.CloudMode(SendStatus.Delivered, dm: false, Broadcast));
        Assert.Equal("bi-cloud-check-fill", SendStatusText.Icon(SendStatus.Delivered));
        Assert.Equal("Delivered to mesh", SendStatusText.Title(SendStatus.Delivered, false));
        Assert.Equal("Failed to deliver to mesh", SendStatusText.Title(SendStatus.Failed, false, Direct));
        Assert.Null(SendStatusText.DataMode(false, Broadcast));
        Assert.Equal(["The relay has this message and passed it on."], SendStatusText.Lines(SendStatus.Delivered, false));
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
        Assert.DoesNotContain("Turn Direct on to reach their app.", SendStatusText.Lines(SendStatus.NotReceived, true, Broadcast, "Alice", true, true));
    }

    [Fact]
    public void TheTooLongLimit_CountsBytesNotCharacters()
        => Assert.True(SendStatusText.TooLongForBroadcast(new string('é', 101), Broadcast)); // 202 bytes

    [Theory]
    [InlineData(SendStatus.Sending, false)]
    [InlineData(SendStatus.Delivered, false)]
    [InlineData(SendStatus.Failed, true)]
    [InlineData(SendStatus.NotReceived, true)]
    public void OnlyAFailedOrNotReceivedMessage_CanBeResent(SendStatus status, bool canResend)
        => Assert.Equal(canResend, SendStatusText.CanResend(status));

    // ---- Composer, request, header ----

    [Theory]
    [InlineData(true, Direct, "Type a message (Direct)")]
    [InlineData(true, Broadcast, "Type a message (Broadcast)")]
    [InlineData(false, Broadcast, "Type a message")]
    [InlineData(false, Direct, "Type a message")]
    public void ThePlaceholder_SaysHowTheNextDmGoes_AndNothingInAChannel(bool dm, DeliveryMode mode, string expected)
        => Assert.Equal(expected, ThreadText.Placeholder(dm, mode));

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
