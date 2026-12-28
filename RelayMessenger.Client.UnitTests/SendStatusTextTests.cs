using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Each row of the plan's status table (docs/direct-delivery-plan.md, UI) and each text of the thread.</summary>
public class SendStatusTextTests
{
    private const DeliveryMode Direct = DeliveryMode.Direct;
    private const DeliveryMode Broadcast = DeliveryMode.Broadcast;

    private const BroadcastRefusal NotApproved = BroadcastRefusal.NotApproved;
    private const BroadcastRefusal Unchecked = BroadcastRefusal.Unchecked;

    private static ChatMessage Dm(DeliveryMode mode = Broadcast, Receipt receipt = Receipt.None, BroadcastRefusal refused = BroadcastRefusal.None)
        => new(7, 2, 4, "Me", "hi", null, true, true, DateTime.UtcNow, Mode: mode, Receipt: receipt, Refused: refused);

    private static ChatMessage InChannel(DeliveryMode mode = Broadcast, BroadcastRefusal refused = BroadcastRefusal.None)
        => Dm(mode, refused: refused) with { IsMessage = false, Channel = "Hikers", To = 0xFFFFFFFF };

    [Theory]
    [InlineData(true, false, Receipt.None, SendStatus.Sending)]
    [InlineData(true, true, Receipt.None, SendStatus.Sending)]
    [InlineData(false, true, Receipt.None, SendStatus.Failed)]
    [InlineData(false, true, Receipt.NeedsKey, SendStatus.Failed)]
    [InlineData(false, false, Receipt.NeedsKey, SendStatus.NotReceived)]
    [InlineData(false, false, Receipt.Unreadable, SendStatus.NotReceived)]
    [InlineData(false, false, Receipt.None, SendStatus.Delivered)]
    public void Of_WaitingBeatsFailedBeatsNotReceived(bool queued, bool failed, Receipt receipt, SendStatus expected)
        => Assert.Equal(expected, SendStatusText.Of(Dm(receipt: receipt), queued, failed, unconfirmed: false));

    /// <summary>The relay did not answer: the message may have arrived, so nothing says that it failed (user, 2026-12-28).</summary>
    [Fact]
    public void WhatTheRelayDidNotConfirm_SaysJustThat_AndCanBeSentAgain()
    {
        foreach (var text in new[] { Dm(), Dm(Direct), InChannel(), InChannel(Direct) })
        {
            var status = SendStatusText.Of(text, queued: false, failed: true, unconfirmed: true);
            Assert.Equal((SendStatus.Unconfirmed, "Unconfirmed", false), (status, SendStatusText.Title(status, text), SendStatusText.IsFailure(status)));
            Assert.Equal(["The relay did not answer, so it may have this message or not. Resend sends it once more, whether it arrived or not."], SendStatusText.Lines(status, text, "Alice"));
        }
        Assert.Equal("bi-question-circle-fill", SendStatusText.Icon(SendStatus.Unconfirmed));
        Assert.Equal(SendStatus.Sending, SendStatusText.Of(Dm(), queued: true, failed: true, unconfirmed: true));                       // sent again
        Assert.Equal(SendStatus.Confirmed, SendStatusText.Of(Dm(receipt: Receipt.Delivered), queued: false, failed: true, unconfirmed: true)); // it had arrived
        Assert.Equal(SendStatus.NotSent, SendStatusText.Of(Dm(refused: NotApproved), queued: false, failed: true, unconfirmed: true));        // nobody has it: that is known
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Of_AConfirmationBeatsQueuedAndFailed(bool queued, bool failed)
    {
        Assert.Equal(SendStatus.Confirmed, SendStatusText.Of(Dm(receipt: Receipt.Delivered), queued, failed, unconfirmed: failed));
        Assert.Equal(SendStatus.Confirmed, SendStatusText.Of(Dm(Direct, Receipt.Delivered, Unchecked), queued, failed, unconfirmed: failed)); // also one that fell back
    }

    // ---- The status table: icon, words, name ----

    [Fact]
    public void AConfirmedDm_ShowsThePersonWithACheckAndDeliveredToRecipient_AndCannotBeResent()
    {
        Assert.Equal("bi-person-check-fill", SendStatusText.Icon(SendStatus.Confirmed));
        Assert.Equal("Delivered to recipient", SendStatusText.Title(SendStatus.Confirmed, Dm(Direct)));
        Assert.False(SendStatusText.IsFailure(SendStatus.Confirmed));
        Assert.Equal(["Alice's device has this message.", "Sent Direct"], SendStatusText.Lines(SendStatus.Confirmed, Dm(Direct), "Alice"));
        Assert.Equal(["Alice's device has this message.", "Sent as Broadcast"], SendStatusText.Lines(SendStatus.Confirmed, Dm(), "Alice"));
    }

    [Theory]
    [InlineData(Direct, "direct")]
    [InlineData(Broadcast, "broadcast")]
    public void ARelayedDm_ShowsTheCheckCloudAndRelayedNotConfirmed_InEitherMode(DeliveryMode mode, string dataMode)
    {
        Assert.Equal("bi-cloud-check-fill", SendStatusText.Icon(SendStatus.Delivered));
        Assert.Equal("Relayed, not confirmed by recipient", SendStatusText.Title(SendStatus.Delivered, Dm(mode)));
        Assert.Equal(dataMode, SendStatusText.DataMode(mode));
        Assert.Equal(mode == Direct ? "Sent Direct" : "Sent as Broadcast", SendStatusText.SentName(mode));
    }

    [Fact]
    public void ARefusedText_ShowsTheFailedIconAndNotReceived()
    {
        Assert.Equal("bi-exclamation-circle-fill conv-status-failed", SendStatusText.Icon(SendStatus.NotReceived));
        Assert.Equal("Not received", SendStatusText.Title(SendStatus.NotReceived, Dm()));
        Assert.True(SendStatusText.IsFailure(SendStatus.NotReceived));
    }

    [Theory]
    [InlineData(Direct)]
    [InlineData(Broadcast)]
    public void AWaitingDm_KeepsTheQueuedIconAndSending_InEitherMode(DeliveryMode mode)
    {
        Assert.Equal("bi-cloud-arrow-up conv-status-queued", SendStatusText.Icon(SendStatus.Sending));
        Assert.Equal("Sending...", SendStatusText.Title(SendStatus.Sending, Dm(mode)));
    }

    [Fact]
    public void AFailedDm_SaysFailedToDeliverWhenDirect_AndTodaysWordsWhenBroadcast()
    {
        Assert.Equal("bi-exclamation-circle-fill conv-status-failed", SendStatusText.Icon(SendStatus.Failed));
        Assert.Equal("Failed to deliver", SendStatusText.Title(SendStatus.Failed, Dm(Direct)));
        Assert.Equal("Failed to deliver to relay", SendStatusText.Title(SendStatus.Failed, Dm()));
    }

    [Fact]
    public void AChannelMessage_NeverSaysDeliveredToRecipient_AndADirectOneNothingOfTheMesh()
    {
        // A channel message has no receipt, so it is only ever relayed, queued or failed.
        var status = SendStatusText.Of(InChannel(), queued: false, failed: false, unconfirmed: false);
        Assert.Equal("bi-cloud-check-fill", SendStatusText.Icon(status));
        Assert.Equal("Delivered to relay", SendStatusText.Title(status, InChannel()));
        Assert.Equal("Relayed", SendStatusText.Title(status, InChannel(Direct)));
        Assert.Equal("Failed to deliver to relay", SendStatusText.Title(SendStatus.Failed, InChannel()));
        Assert.Equal("Failed to deliver", SendStatusText.Title(SendStatus.Failed, InChannel(Direct)));
        Assert.Equal(["The relay has this message and passed it on."], SendStatusText.Lines(status, InChannel()));
    }

    // ---- The dialog ----

    [Fact]
    public void TheDialogOfARelayedDm_EndsWithHowItWent()
    {
        var lines = SendStatusText.Lines(SendStatus.Delivered, Dm(Direct));
        Assert.Equal("The relay has this message. Whether the recipient got it is not known.", lines[0]);
        Assert.Equal("Sent Direct", lines[^1]);
        Assert.Equal("Sent as Broadcast", SendStatusText.Lines(SendStatus.Delivered, Dm())[^1]);
        Assert.Empty(SendStatusText.Details(SendStatus.Delivered, Dm())); // the table is about a refused Broadcast only
    }

    [Fact]
    public void TheDialogOfARefusal_GivesTheReasonOfThatRefusal()
    {
        Assert.Equal(["Alice does not have your key yet."], SendStatusText.Lines(SendStatus.NotReceived, Dm(receipt: Receipt.NeedsKey), "Alice"));
        Assert.Equal(["Alice could not read this message."], SendStatusText.Lines(SendStatus.NotReceived, Dm(receipt: Receipt.Unreadable), "Alice"));
    }

    // ---- A refused Broadcast (docs/conversation-modes-plan.md §4.5) ----

    [Fact]
    public void ABroadcastThatWentDirect_IsAPartialSuccess_NeitherGreenNorRed_AndSaysWhatHappenedOnEachWayAndWhy()
    {
        var text = InChannel(Direct, Unchecked);
        var status = SendStatusText.Of(text, queued: false, failed: false, unconfirmed: false);

        Assert.Equal(SendStatus.FellBack, status);
        Assert.Equal("Broadcast failed, sent Direct", SendStatusText.Title(status, text));
        Assert.Equal("bi-exclamation-triangle", SendStatusText.Icon(status));
        Assert.False(SendStatusText.IsFailure(status));
        Assert.Equal([new("Sent as", "Broadcast"), new("Web apps", "Sent", true), new("Radios", "Not sent", false)], SendStatusText.Details(status, text));
        Assert.Equal(["The server could not check the approval."], SendStatusText.Lines(status, text));
        Assert.Equal(["Broadcast is no longer approved for this channel."], SendStatusText.Lines(status, InChannel(Direct, NotApproved)));
        Assert.Equal(["Broadcast is no longer approved for this conversation."], SendStatusText.Lines(status, Dm(Direct, refused: NotApproved), "Alice"));
    }

    [Fact]
    public void WhileTheDirectCopyIsOnItsWay_OrWhenItFailedToo_TheWebAppsDoNotHaveIt()
    {
        var text = InChannel(Direct, NotApproved);
        Assert.Equal(SendStatus.Sending, SendStatusText.Of(text, queued: true, failed: false, unconfirmed: false));
        Assert.Equal(new SendDetail("Web apps", "Sending..."), SendStatusText.Details(SendStatus.Sending, text)[1]);
        var failed = SendStatusText.Of(text, queued: false, failed: true, unconfirmed: false);
        Assert.Equal(("Failed to deliver", true), (SendStatusText.Title(failed, text), SendStatusText.IsFailure(failed)));
        Assert.Equal(new SendDetail("Web apps", "Not sent", false), SendStatusText.Details(failed, text)[1]);
    }

    [Fact]
    public void AMessageThatCouldGoNowhereElse_IsNotSent_WithTheReason()
    {
        var text = Dm(refused: NotApproved);
        var status = SendStatusText.Of(text, queued: false, failed: true, unconfirmed: false);
        Assert.Equal((SendStatus.NotSent, "Not sent", true), (status, SendStatusText.Title(status, text), SendStatusText.IsFailure(status)));
        Assert.Equal(["Broadcast is no longer approved for this conversation."], SendStatusText.Lines(status, text, "Summit"));
        Assert.Equal(new SendDetail("Web apps", "Not sent", false), SendStatusText.Details(status, text)[1]);
    }

    [Theory]
    [InlineData(SendStatus.Sending, true, null, SendOffer.None)]
    [InlineData(SendStatus.Delivered, true, null, SendOffer.None)]
    [InlineData(SendStatus.Confirmed, true, null, SendOffer.None)]
    [InlineData(SendStatus.Failed, true, null, SendOffer.Resend)]
    [InlineData(SendStatus.Unconfirmed, true, null, SendOffer.Resend)]
    [InlineData(SendStatus.Unconfirmed, false, ApprovalState.Denied, SendOffer.Resend)]
    [InlineData(SendStatus.Failed, false, ApprovalState.Denied, SendOffer.Resend)] // it goes the way the user sends there now
    [InlineData(SendStatus.NotReceived, true, null, SendOffer.Resend)]
    [InlineData(SendStatus.FellBack, true, ApprovalState.Approved, SendOffer.Resend)]
    [InlineData(SendStatus.FellBack, false, ApprovalState.Denied, SendOffer.AskAdmin)]
    [InlineData(SendStatus.FellBack, false, ApprovalState.Unknown, SendOffer.AskAdmin)]
    [InlineData(SendStatus.FellBack, false, ApprovalState.Approved, SendOffer.None)] // the user sends Direct now, and it went Direct
    [InlineData(SendStatus.NotSent, true, ApprovalState.Approved, SendOffer.TryAgain)]
    [InlineData(SendStatus.NotSent, false, ApprovalState.None, SendOffer.AskAdmin)]
    [InlineData(SendStatus.NotSent, false, ApprovalState.Approved, SendOffer.TryAgain)] // the user switched to Direct meanwhile
    public void TheDialogOffers_WhatCanBeDoneNow(SendStatus status, bool onBroadcast, ApprovalState? approval, SendOffer offer)
        => Assert.Equal(offer, SendStatusText.Offer(status, onBroadcast, approval));

    [Fact]
    public void EachOffer_HasItsWord()
    {
        SendOffer[] offers = [SendOffer.None, SendOffer.Resend, SendOffer.TryAgain, SendOffer.AskAdmin];
        Assert.Equal([null, "Resend", "Try again", "Ask the admin"], offers.Select(o => SendStatusText.OfferLabel(o)));
        Assert.Equal([null, "Resend", "Try again", "Approve"], offers.Select(o => SendStatusText.OfferLabel(o, admin: true)));
    }

    // ---- What stands in the way of writing ----

    [Theory]
    [InlineData(ApprovalState.None, "Broadcast needs an admin's approval", "Ask the admin")]
    [InlineData(ApprovalState.Unknown, "Broadcast needs an admin's approval", "Ask the admin")]
    [InlineData(ApprovalState.Pending, "Waiting for approval", null)]
    [InlineData(ApprovalState.Denied, "Not approved by the admin", "Ask again")]
    [InlineData(ApprovalState.Approved, null, null)]
    public void AnApproval_SaysWhereItStands_AndWhatToTap(ApprovalState approval, string? state, string? button)
        => Assert.Equal((state, button), (BroadcastApprovalText.State(approval), BroadcastApprovalText.Button(approval)));

    [Fact]
    public void AClosedTextField_SaysWhatIsMissing()
    {
        Assert.Null(SendBlockText.Of(SendBlock.None, "Summit"));
        Assert.Contains("public key", SendBlockText.Of(SendBlock.NoKey, "Summit"));
        Assert.Equal("Messages to Summit go over the mesh. An admin has to approve that.", SendBlockText.Of(SendBlock.NotApproved, "Summit"));
        Assert.Equal("Summit does not know you yet. Send on Broadcast in a channel it is on.", SendBlockText.Of(SendBlock.DoesNotKnowUs, "Summit"));
    }

    [Theory]
    [InlineData(Direct, AnnounceState.Waiting, BroadcastRefusal.None, "Hikers: sending...")]
    [InlineData(Direct, AnnounceState.Sent, BroadcastRefusal.None, "Hikers: sent Direct, to web apps")]
    [InlineData(Broadcast, AnnounceState.Sent, BroadcastRefusal.None, "Hikers: sent on Broadcast")]
    [InlineData(Broadcast, AnnounceState.Failed, BroadcastRefusal.None, "Hikers: not confirmed")]
    [InlineData(Direct, AnnounceState.Sent, Unchecked, "Hikers: Broadcast failed, sent Direct. The server could not check the approval.")]
    [InlineData(Direct, AnnounceState.Failed, NotApproved, "Hikers: not confirmed. Broadcast is no longer approved for this channel.")]
    public void AnAnnounce_SaysWhereItWent(DeliveryMode mode, AnnounceState state, BroadcastRefusal refused, string line)
        => Assert.Equal(line, AnnounceText.Line(new AnnounceLine("Hikers", mode, state, refused)));

    // ---- Composer, request, header ----

    [Fact]
    public void ThePlaceholder_IsTheSameInADmAndAChannel()
        => Assert.Equal("Type a message", ThreadText.Placeholder);

    [Fact]
    public void ARequestsLine_NamesTheSender()
        => Assert.Equal("Sam Field is not in your conversations yet.", ThreadText.RequestNote("Sam Field"));

    [Theory]
    [InlineData(Direct, "", "Message settings · Direct")]
    [InlineData(Broadcast, " · Stored on the server", "Message settings · Broadcast · Stored on the server")]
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
