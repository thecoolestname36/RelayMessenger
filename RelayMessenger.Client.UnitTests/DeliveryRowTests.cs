using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>What "How you send" shows on a message's settings page: the three states and the unproven line.</summary>
public class DeliveryRowTests
{
    [Fact]
    public void Direct_SaysWhoseWebAppGetsIt()
    {
        var row = DeliveryRow.From(DeliveryMode.Direct, unseen: false, WebDmStatus.Ready, "Alice");

        Assert.Equal("To Alice's web app", row.Text);
        Assert.False(row.DirectDisabled);
    }

    [Fact]
    public void Broadcast_ToSomebodyWithTheWebApp_LeavesDirectToChoose()
    {
        var row = DeliveryRow.From(DeliveryMode.Broadcast, unseen: false, WebDmStatus.Ready, "Alice");

        Assert.Equal("To Alice over the mesh", row.Text);
        Assert.False(row.DirectDisabled);
    }

    [Fact]
    public void ARadioAlone_HasNoDirect_AndTheLineSaysWhy()
    {
        var row = DeliveryRow.From(DeliveryMode.Broadcast, unseen: true, WebDmStatus.Ready, "Ridge Runner");

        Assert.Equal("Only seen on a radio. Direct needs the web app.", row.Text);
        Assert.True(row.DirectDisabled);
    }

    [Theory]
    [InlineData(WebDmStatus.Unproven, true)]
    [InlineData(WebDmStatus.Ready, false)]
    [InlineData(WebDmStatus.NotConnected, false)]
    public void TheUnprovenLine_ShowsOnlyForAConnectionWhoseKeyWasNotConfirmed(WebDmStatus connection, bool shown)
    {
        Assert.Equal(shown, DeliveryRow.From(DeliveryMode.Direct, false, connection, "Alice").ShowUnproven);
    }

    [Fact]
    public void AnUnprovenConnection_LeavesDirectToChoose()
    {
        var row = DeliveryRow.From(DeliveryMode.Direct, unseen: false, WebDmStatus.Unproven, "Alice");

        Assert.False(row.DirectDisabled);
    }

    [Fact]
    public async Task ForAPeer_ReadsTheModeAndTheLockFromTheDeliveryService()
    {
        var relay = new FakeRelay();
        var me = await DirectPeer.StartAsync(relay, "Mia");
        var other = await DirectPeer.StartAsync(relay, "Sam");
        await me.Delivery.EnsureLoadedAsync();
        var peer = other.Me.NodeNum;

        var locked = DeliveryRow.For(me.Delivery, WebDmStatus.Ready, peer, "Sam");
        Assert.True(locked.DirectDisabled);

        me.Know(other);
        Assert.Equal(DeliveryMode.Direct, DeliveryRow.For(me.Delivery, WebDmStatus.Ready, peer, "Sam").Mode);

        await me.Router.ChooseBroadcastAsync(ConversationKey.ForDirect(peer));
        var off = DeliveryRow.For(me.Delivery, WebDmStatus.Ready, peer, "Sam");
        Assert.Equal(DeliveryMode.Broadcast, off.Mode);
        Assert.False(off.DirectDisabled);
    }
}
