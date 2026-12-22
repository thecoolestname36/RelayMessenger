using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class LinkActivityGateTests
{
    [Fact]
    public void AFlood_IsShownAtMostOncePerGap()
    {
        var gate = new LinkActivityGate();
        var shown = Enumerable.Range(0, 200).Count(i => gate.Allow(LinkActivity.Received, 5 * i)); // 200 packets in a second
        Assert.Equal(4, shown); // at 0, 250, 500 and 750 ms
    }

    [Fact]
    public void EachDirection_HasItsOwnGap()
    {
        var gate = new LinkActivityGate();
        Assert.True(gate.Allow(LinkActivity.Received, 0));
        Assert.True(gate.Allow(LinkActivity.Sent, 0));
        Assert.False(gate.Allow(LinkActivity.Sent, 249));
        Assert.True(gate.Allow(LinkActivity.Sent, 250));
    }
}
