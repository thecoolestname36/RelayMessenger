using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class ShareComposerTests
{
    private static ShareComposer Getting(out int attempt)
    {
        var s = ShareComposer.Typing.OpenShare().StartGetting();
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
        var s = ShareComposer.Typing.OpenShare().SetPrecise(false);
        Assert.False(s.Precise);
        Assert.True(s.Cancel().OpenShare().Precise);
    }

    [Fact]
    public void Cancel_LeadsBackToTyping()
    {
        var s = ShareComposer.Typing.OpenShare().Cancel();
        Assert.Equal(ShareStage.Typing, s.Stage);
        Assert.False(s.IsOpen);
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
        Assert.Same(s, s.StartGetting());
    }

    [Fact]
    public void Failure_ShowsTheReason_AndPressingAgainTriesAgain()
    {
        var s = Getting(out var a).Failed(a, "denied");
        Assert.True(s.IsFailed);
        Assert.Equal("denied", s.Reason);
        var again = s.StartGetting();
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
        var reopened = s.Cancel().OpenShare().StartGetting();
        Assert.False(reopened.Accepts(first));
        Assert.True(reopened.Accepts(reopened.Attempt));
    }

    [Fact]
    public void TheSwitch_FollowsTheTextAndCannotChangeWhileGetting()
    {
        var s = ShareComposer.Typing.OpenShare();
        Assert.Equal("Precise location", s.SwitchLabel);
        Assert.Equal("Approximate location", s.SetPrecise(false).SwitchLabel);
        var g = s.StartGetting();
        Assert.True(g.SetPrecise(false).Precise);
    }

    [Fact]
    public void Texts_FollowTheModeAndTheName()
    {
        Assert.Equal("Share your location with Ann", ShareComposer.Title("Ann"));
        Assert.Equal("Your position, and a message that opens your node", ShareComposer.Sub(DeliveryMode.Broadcast));
        Assert.Equal("One sealed message with your position; nothing reaches a radio", ShareComposer.Sub(DeliveryMode.Direct));
    }
}
