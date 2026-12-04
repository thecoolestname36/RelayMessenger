using Microsoft.JSInterop;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class MapChatDockTests
{
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly Mock<IJSRuntime> _js = new();
    private readonly AppNavigationState _nav = new();

    private MapChatDock Dock(bool ios, string? saved)
    {
        _js.Setup(j => j.InvokeAsync<bool>("relayMessenger.ui.isIos", It.IsAny<object?[]?>())).ReturnsAsync(ios);
        _storage.Setup(s => s.GetItemAsync(MapChatDock.StorageKey)).ReturnsAsync(saved);
        return new MapChatDock(_storage.Object, _js.Object, _nav);
    }

    [Fact]
    public async Task OnIos_TheFeatureIsNotOffered_AndASavedChoiceIsIgnored()
    {
        var dock = Dock(ios: true, saved: "1");
        await dock.LoadAsync();

        Assert.False(dock.Supported);
        Assert.False(dock.IsDocked);
        Assert.False(_nav.MapChatDocked);

        await dock.SetDockedAsync(true); // nothing can ask for it, but it must not stick either
        Assert.False(dock.IsDocked);
        _storage.Verify(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData(null, false)]
    public async Task Elsewhere_TheSavedChoiceIsRestored(string? saved, bool docked)
    {
        var dock = Dock(ios: false, saved);
        await dock.LoadAsync();

        Assert.True(dock.Supported);
        Assert.Equal(docked, dock.IsDocked);
    }

    [Fact]
    public async Task SetDocked_UpdatesTheNavigationState_AndSavesTheChoice()
    {
        var dock = Dock(ios: false, saved: null);
        await dock.LoadAsync();

        await dock.SetDockedAsync(true);
        Assert.True(_nav.MapChatDocked);
        _storage.Verify(s => s.SetItemAsync(MapChatDock.StorageKey, "1"), Times.Once);

        await dock.SetDockedAsync(false);
        Assert.False(dock.IsDocked);
        _storage.Verify(s => s.SetItemAsync(MapChatDock.StorageKey, "0"), Times.Once);
    }

    [Fact]
    public async Task WhenTheBrowserCannotBeAsked_TheFeatureStaysOff()
    {
        _js.Setup(j => j.InvokeAsync<bool>("relayMessenger.ui.isIos", It.IsAny<object?[]?>())).ThrowsAsync(new JSException("no"));
        var dock = new MapChatDock(_storage.Object, _js.Object, _nav);

        await dock.LoadAsync();

        Assert.False(dock.Supported);
    }

    [Fact]
    public async Task AFailedLoad_IsTriedAgainOnTheNextCall()
    {
        var calls = 0;
        _js.Setup(j => j.InvokeAsync<bool>("relayMessenger.ui.isIos", It.IsAny<object?[]?>()))
            .Returns(() => ++calls == 1 ? throw new JSException("not ready") : ValueTask.FromResult(false));
        _storage.Setup(s => s.GetItemAsync(MapChatDock.StorageKey)).ReturnsAsync("1");
        var dock = new MapChatDock(_storage.Object, _js.Object, _nav);

        await dock.LoadAsync();
        Assert.False(dock.Supported);

        await dock.LoadAsync();
        Assert.True(dock.Supported);
        Assert.True(dock.IsDocked);
    }
}
