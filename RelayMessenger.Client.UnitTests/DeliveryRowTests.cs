using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>What a DM's "Delivery" section shows (docs/direct-delivery-plan.md, UI, DM settings page): the three states and the unproven line.</summary>
public class DeliveryRowTests
{
    [Fact]
    public void On_SaysDirect_WithTheSwitchOn_AndTheDirectCloudGreen()
    {
        var row = DeliveryRow.From(DeliveryMode.Direct, locked: false, WebDmStatus.Ready, "Alice");

        Assert.Equal("Direct: web app to web app. Radios are left out.", row.Text);
        Assert.True(row.SwitchOn);
        Assert.False(row.SwitchDisabled);
        Assert.True(row.IsGreen(DeliveryMode.Direct));
        Assert.False(row.IsGreen(DeliveryMode.Broadcast));
    }

    [Fact]
    public void Off_SaysBroadcast_WithTheSwitchOffButUsable_AndTheBroadcastCloudGreen()
    {
        var row = DeliveryRow.From(DeliveryMode.Broadcast, locked: false, WebDmStatus.Ready, "Alice");

        Assert.Equal("Broadcast: everyone on this server, radios included.", row.Text);
        Assert.False(row.SwitchOn);
        Assert.False(row.SwitchDisabled);
        Assert.True(row.IsGreen(DeliveryMode.Broadcast));
        Assert.False(row.IsGreen(DeliveryMode.Direct));
    }

    [Fact]
    public void OffAndLocked_NamesThePerson_AndDisablesTheSwitch()
    {
        var row = DeliveryRow.From(DeliveryMode.Broadcast, locked: true, WebDmStatus.Ready, "Ridge Runner");

        Assert.Equal("Broadcast: Ridge Runner has not been seen on the web app.", row.Text);
        Assert.False(row.SwitchOn);
        Assert.True(row.SwitchDisabled);
        Assert.True(row.IsGreen(DeliveryMode.Broadcast));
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
    public void AnUnprovenConnection_LeavesTheSwitchWorking()
    {
        var row = DeliveryRow.From(DeliveryMode.Direct, locked: false, WebDmStatus.Unproven, "Alice");

        Assert.False(row.SwitchDisabled);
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
        Assert.True(locked.Locked);
        Assert.True(locked.SwitchDisabled);

        me.Know(other);
        Assert.Equal(DeliveryMode.Direct, DeliveryRow.For(me.Delivery, WebDmStatus.Ready, peer, "Sam").Mode);

        await me.Router.SetDirectDeliveryAsync(peer, false);
        var off = DeliveryRow.For(me.Delivery, WebDmStatus.Ready, peer, "Sam");
        Assert.Equal(DeliveryMode.Broadcast, off.Mode);
        Assert.False(off.SwitchDisabled);
    }
}
