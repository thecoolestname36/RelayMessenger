using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class ChannelShowOnMapTests
{
    private const string Key = "mesh_channels";
    private const string Own = "AAECAwQFBgcICQoLDA0ODw==";
    private readonly Dictionary<string, string> _store = new();
    private readonly ChannelService _channels;

    public ChannelShowOnMapTests()
    {
        var storage = new Mock<IStorageInterop>();
        storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => _store.GetValueOrDefault(k));
        storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { _store[k] = v; return Task.CompletedTask; });
        _channels = new ChannelService(storage.Object, NullLogger<ChannelService>.Instance);
    }

    [Fact]
    public void Default_IsShown() => Assert.True(new ChannelConfig("A", "AQ==").ShowOnMap);

    [Fact]
    public void AChannelSavedBeforeTheFieldExisted_LoadsAsShown()
    {
        var old = JsonSerializer.Deserialize<ChannelConfig>("""{"Name":"A","Psk":"AQ==","PositionPrecision":13,"BroadcastPosition":false,"PositionRequests":false}""")!;
        Assert.True(old.ShowOnMap);
    }

    [Fact]
    public async Task StoredListWithoutTheField_LoadsShown()
    {
        _store[Key] = """[{"Name":"A","Psk":"AQ==","PositionPrecision":13,"BroadcastPosition":false,"PositionRequests":false}]""";
        await _channels.LoadAsync();
        Assert.True(Assert.Single(_channels.Configs).ShowOnMap);
    }

    [Fact]
    public async Task SetShowOnMap_SavesImmediately_RaisesEvents_AndIgnoresNoChangeAndUnknownNames()
    {
        await _channels.SaveAsync([new("A", "AQ=="), new("B", Own)]);
        var raised = 0;
        _channels.OnChannelsChanged += () => raised++;

        await _channels.SetShowOnMapAsync("B", false);
        await _channels.SetShowOnMapAsync("B", false);
        await _channels.SetShowOnMapAsync("Nope", false);

        Assert.Equal(1, raised);
        Assert.False(_channels.Find("B")!.ShowOnMap);
        Assert.Equal([true, false], JsonSerializer.Deserialize<List<ChannelConfig>>(_store[Key])!.Select(c => c.ShowOnMap));
    }

    [Fact]
    public async Task ShowAll_ShowsEveryChannel()
    {
        await _channels.SaveAsync([new("A", "AQ==", ShowOnMap: false), new("B", Own, ShowOnMap: false)]);
        await _channels.ShowAllOnMapAsync();
        Assert.All(_channels.Configs, c => Assert.True(c.ShowOnMap));
    }

    [Fact]
    public async Task OtherSaves_KeepTheFlag()
    {
        await _channels.SaveAsync([new("A", "AQ==", ShowOnMap: false), new("B", Own)]);
        await _channels.SetBroadcastAsync(0);
        await _channels.SaveAsync([_channels.Configs[1], _channels.Configs[0]]);
        Assert.False(_channels.Find("A")!.ShowOnMap);
        Assert.True(_channels.Find("B")!.ShowOnMap);
    }

    [Fact]
    public void InviteLinks_DoNotCarryIt()
    {
        var url = ChannelLink.ShareUrl("https://host/", new ChannelConfig("Ops", Own, 17, ShowOnMap: false));
        Assert.True(ChannelLink.TryParse(url, out var channels, out _));
        Assert.True(Assert.Single(channels).ShowOnMap);
        Assert.Equal(ChannelLink.Encode(new ChannelConfig("Ops", Own, 17, ShowOnMap: false)), ChannelLink.Encode(new ChannelConfig("Ops", Own, 17)));
    }

    [Fact]
    public async Task Join_NewChannelIsShown_AndAKeyReplacementKeepsTheSavedValue()
    {
        await _channels.SaveAsync([new("A", "AQ==", ShowOnMap: false)]);

        await _channels.JoinAsync([new ChannelConfig("A", Own), new ChannelConfig("New", Own)]);

        Assert.Equal(Own, _channels.Find("A")!.Psk);
        Assert.False(_channels.Find("A")!.ShowOnMap);
        Assert.True(_channels.Find("New")!.ShowOnMap);
    }

    [Theory]
    [InlineData(true, true, true, true)]    // untouched draft: the stored value wins
    [InlineData(true, true, false, false)]  // map checkbox turned it off meanwhile: not reverted
    [InlineData(false, true, true, false)]  // the draft turned it off
    [InlineData(true, false, false, true)]  // the draft turned it on
    [InlineData(false, false, true, true)]  // untouched draft, stored on
    public void Merge_TakesTheDraftOnlyWhenItChanged(bool draft, bool opened, bool stored, bool expected)
        => Assert.Equal(expected, ChannelService.MergeShowOnMap(draft, opened, stored));

    [Fact]
    public async Task WhenStorageRefuses_TheMapChoiceStillApplies_WithoutThrowing()
    {
        var storage = new Mock<IStorageInterop>();
        var channels = new ChannelService(storage.Object, NullLogger<ChannelService>.Instance);
        await channels.SaveAsync([new("A", "AQ=="), new("B", Own)]);
        storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).ThrowsAsync(new JSException("quota"));
        var raised = 0;
        channels.OnChannelsChanged += () => raised++;

        await channels.SetShowOnMapAsync("B", false);
        Assert.False(channels.Find("B")!.ShowOnMap);

        await channels.ShowAllOnMapAsync();
        Assert.True(channels.Find("B")!.ShowOnMap);
        Assert.Equal(2, raised);
    }
}
