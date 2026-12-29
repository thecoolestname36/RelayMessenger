using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class ShareComposerTests
{
    private static readonly DateTime T0 = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
    /// <summary>Well after share mode opened: Send location takes a press.</summary>
    private static readonly DateTime Later = T0 + ShareComposer.ArmDelay;

    private static ShareComposer Getting(out int attempt)
    {
        var s = ShareComposer.Typing.OpenShare(T0).StartGetting(Later);
        attempt = s.Attempt;
        return s;
    }

    [Fact]
    public void ShareMode_IsOfferedOnlyInADmWithAKeyThatIsNotARequest()
    {
        Assert.True(ShareComposer.Offered(isDirect: true, isRequest: false, hasKey: true));
        Assert.False(ShareComposer.Offered(false, false, true));   // channel
        Assert.False(ShareComposer.Offered(true, true, true));     // request
        Assert.False(ShareComposer.Offered(true, false, false));   // key missing
    }

    [Fact]
    public void Send_IsEnabledOnAnEmptyFieldOnlyWhereShareModeIsOffered()
    {
        Assert.True(ShareComposer.SendEnabled(canSend: true, offered: true, sending: false, blank: true, tooLong: false));
        Assert.False(ShareComposer.SendEnabled(true, false, false, true, false));
        Assert.True(ShareComposer.SendEnabled(true, false, false, false, false));
        Assert.False(ShareComposer.SendEnabled(true, true, false, false, true));
        Assert.False(ShareComposer.SendEnabled(false, true, false, true, false));
        Assert.False(ShareComposer.SendEnabled(true, true, true, true, false));
    }

    [Fact]
    public void Send_WithNothingTyped_OpensShareMode_WithTextItSends()
    {
        Assert.Equal(SendAction.OpenShare, ShareComposer.OnSend(offered: true, blank: true));
        Assert.Equal(SendAction.SendText, ShareComposer.OnSend(true, false));
        Assert.Equal(SendAction.None, ShareComposer.OnSend(false, true));
        Assert.Equal(SendAction.SendText, ShareComposer.OnSend(false, false));
    }

    [Fact]
    public void Placeholder_MentionsLocationOnlyWhereOffered()
    {
        Assert.Equal("Type a message or send location", ShareComposer.Placeholder(true));
        Assert.Equal("Type a message", ShareComposer.Placeholder(false));
    }

    [Fact]
    public void OpenShare_StartsPrecise_EachTime()
    {
        var s = ShareComposer.Typing.OpenShare(T0).SetPrecise(false);
        Assert.False(s.Precise);
        Assert.True(s.Cancel().OpenShare(T0).Precise);
    }

    [Fact]
    public void Cancel_LeadsBackToTyping()
    {
        var s = ShareComposer.Typing.OpenShare(T0).Cancel();
        Assert.Equal(ShareStage.Typing, s.Stage);
        Assert.False(s.IsOpen);
    }

    [Fact]
    public void Typing_LeavesShareMode_InEveryStage_AndALateFixIsNotAccepted()
    {
        Assert.Equal(ShareStage.Typing, ShareComposer.Typing.OpenShare(T0).Typed().Stage);
        var s = Getting(out var a);
        var typed = s.Typed();
        Assert.False(typed.IsOpen);
        Assert.False(typed.Accepts(a));
        Assert.Equal(ShareStage.Typing, typed.Sent(a).Stage);
        Assert.Same(ShareComposer.Typing, ShareComposer.Typing.Typed());
    }

    [Fact]
    public void Getting_ThenSent_GoesBackToTyping()
    {
        var s = Getting(out var a);
        Assert.True(s.IsGetting);
        Assert.Equal("Getting your location…", s.SendLabel);
        Assert.Equal(ShareStage.Typing, s.Sent(a).Stage);
    }

    [Fact]
    public void Getting_CannotStartTwice()
    {
        var s = Getting(out _);
        Assert.Same(s, s.StartGetting(Later));
    }

    [Fact]
    public void Failure_ShowsTheReason_AndPressingAgainTriesAgain()
    {
        var s = Getting(out var a).Failed(a, "denied");
        Assert.True(s.IsFailed);
        Assert.Equal("denied", s.Reason);
        var again = s.StartGetting(Later);
        Assert.True(again.IsGetting);
        Assert.Null(again.Reason);
        Assert.NotEqual(a, again.Attempt);
    }

    [Fact]
    public void CancelWhileGetting_ThenALateFix_IsNotAccepted()
    {
        var s = Getting(out var a);
        var cancelled = s.Cancel();
        Assert.False(cancelled.Accepts(a));
        Assert.Equal(ShareStage.Typing, cancelled.Sent(a).Stage);
        Assert.Equal(ShareStage.Typing, cancelled.Failed(a, "late").Stage);
    }

    [Fact]
    public void ALateFixOfAnEarlierPress_IsNotAcceptedAfterReopening()
    {
        var s = Getting(out var first);
        var reopened = s.Cancel().OpenShare(T0).StartGetting(Later);
        Assert.False(reopened.Accepts(first));
        Assert.True(reopened.Accepts(reopened.Attempt));
    }

    [Fact]
    public void TheSwitch_FollowsTheTextAndCannotChangeWhileGetting()
    {
        var s = ShareComposer.Typing.OpenShare(T0);
        Assert.Equal("Share your precise location in this conversation", s.SwitchLabel);
        Assert.Equal("Share your approximate location in this conversation", s.SetPrecise(false).SwitchLabel);
        var g = s.StartGetting(Later);
        Assert.True(g.SetPrecise(false).Precise);
    }

    [Fact]
    public void Texts_AreTheSameInBothModes_AndNameNobody()
    {
        Assert.Equal("Share your location", ShareComposer.GroupLabel);
        Assert.Equal("Share your precise location in this conversation", ShareComposer.Typing.OpenShare(T0).SwitchLabel);
        Assert.Equal("Share your approximate location in this conversation", ShareComposer.Typing.OpenShare(T0).SetPrecise(false).SwitchLabel);
    }

    // ---- A double tap on Send must not share (the button turns into Send location under the same finger) ----

    [Theory]
    [InlineData(0)]
    [InlineData(120)]
    [InlineData(250)]
    [InlineData(599)]
    public void TheSecondPressOfADoubleTapOnSend_SharesNothing(int msAfterOpening)
    {
        var open = ShareComposer.Typing.OpenShare(T0);
        var at = T0.AddMilliseconds(msAfterOpening);

        Assert.False(open.IsArmed(at));
        var pressed = open.StartGetting(at);
        Assert.Same(open, pressed);            // nothing changed: no fix is asked for
        Assert.False(pressed.IsGetting);
        Assert.Equal(ShareStage.Share, pressed.Stage); // share mode stays open, as the first press left it
    }

    [Fact]
    public void APressAfterTheArmDelay_Shares()
    {
        var open = ShareComposer.Typing.OpenShare(T0);
        Assert.True(open.IsArmed(T0 + ShareComposer.ArmDelay));
        Assert.True(open.StartGetting(T0 + ShareComposer.ArmDelay).IsGetting);
    }

    [Fact]
    public void TheArmDelay_StartsAgainEachTimeShareModeOpens_AndNeverHoldsARetry()
    {
        var reopenedAt = T0.AddMinutes(1);
        var reopened = ShareComposer.Typing.OpenShare(T0).Cancel().OpenShare(reopenedAt);
        Assert.False(reopened.StartGetting(reopenedAt.AddMilliseconds(100)).IsGetting);

        // After a failure the button is pressed again at once: the delay counts from opening, not from the failure.
        var failed = Getting(out var a).Failed(a, "denied");
        Assert.True(failed.StartGetting(Later.AddMilliseconds(1)).IsGetting);
    }

    [Fact]
    public void AClockSetBack_NeverLocksSendLocation()
        => Assert.True(ShareComposer.Typing.OpenShare(T0).StartGetting(T0.AddHours(-1)).IsGetting);

    [Fact]
    public void OpeningAgainWhileOpen_DoesNotRestartTheDelay()
    {
        var open = ShareComposer.Typing.OpenShare(T0);
        Assert.Same(open, open.OpenShare(T0.AddSeconds(5)));
    }
}
