using Microsoft.JSInterop;
using Moq;
using RelayMessenger.Client.Interops;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class TabLockInteropTests
{
    [Theory]
    [InlineData("active", TabState.Active)]
    [InlineData("waiting", TabState.Waiting)]
    [InlineData("unsupported", TabState.Unsupported)]
    public void Parse_MapsTheScriptsStates(string text, TabState expected) => Assert.Equal(expected, TabLockInterop.Parse(text));

    [Fact]
    public void Parse_RefusesAnUnknownState() => Assert.Throws<InvalidOperationException>(() => TabLockInterop.Parse("maybe"));

    [Fact]
    public async Task TakeOver_CallsTheScript()
    {
        var js = new Mock<IJSRuntime>();
        js.Setup(j => j.InvokeAsync<bool>("relayMessenger.tabLock.takeOver", It.IsAny<object?[]?>())).ReturnsAsync(true);
        Assert.True(await new TabLockInterop(js.Object).TakeOverAsync());
    }
}
