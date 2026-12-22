using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class MapChannelSelectionTests
{
    private readonly Dictionary<string, string> _store = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly ChannelService _channels;

    public MapChannelSelectionTests()
    {
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => _store.GetValueOrDefault(k));
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { _store[k] = v; return Task.CompletedTask; });
        _channels = new ChannelService(_storage.Object, NullLogger<ChannelService>.Instance);
    }

    private static ChannelConfig Chan(string name, bool broadcast = false) => new(name, "AQ==", BroadcastPosition: broadcast);

    private MapChannelSelection Create() => new(_channels);

    private async Task<MapChannelSelection> LoadedAsync(params string[] channelNames)
    {
        await _channels.SaveAsync(channelNames.Select(n => Chan(n)));
        var s = Create();
        await s.LoadAsync();
        return s;
    }

    private List<ChannelConfig> Stored() => JsonSerializer.Deserialize<List<ChannelConfig>>(_store[ChannelStoreKey])!;

    [Fact]
    public async Task EveryChannelIsShownByDefault_InSlotOrder()
    {
        var s = await LoadedAsync("Alpha", "Beta", "Gamma");

        Assert.Equal(["Alpha", "Beta", "Gamma"], s.Checked);
        Assert.False(s.AnyUnchecked);
    }

    [Fact]
    public async Task OnChanged_Fires_WhenTheShownSetMatchesTheDefaultsSeenBeforeLoading()
    {
        var defaults = _channels.Configs.Select(c => c.Name).ToList(); // what a selection created before loading sees
        _store[ChannelStoreKey] = JsonSerializer.Serialize(new[] { new ChannelConfig(defaults[0], "AQ=="), Chan("Ops") });
        var fresh = new ChannelService(_storage.Object, NullLogger<ChannelService>.Instance);
        var s = new MapChannelSelection(fresh); // created before the saved channels load
        await s.LoadAsync();
        var fired = 0;
        s.OnChanged += () => fired++;

        await s.SetCheckedAsync("Ops", false); // back to exactly the pre-load set

        Assert.Equal(defaults, s.Checked);
        Assert.Equal(1, fired);
    }

    [Fact]
    public async Task EveryChannelIsShownByDefault_WithOrWithoutABroadcastChannel()
    {
        await _channels.SaveAsync([Chan("Alpha"), Chan("Beta", broadcast: true)]);
        var s = Create();
        await s.LoadAsync();
        Assert.Equal(["Alpha", "Beta"], s.Checked);

        await _channels.SetBroadcastAsync(null);
        Assert.Equal(["Alpha", "Beta"], s.Checked);
    }

    [Fact]
    public async Task Unchecking_IsSavedWithTheChannels_AndComesBackOnTheNextLoad()
    {
        var s = await LoadedAsync("Alpha", "Beta", "Gamma");

        await s.SetCheckedAsync("Beta", false);

        Assert.Equal(["Alpha", "Gamma"], s.Checked);
        Assert.True(s.AnyUnchecked);
        Assert.Equal([true, false, true], Stored().Select(c => c.ShowOnMap));
        var fresh = new ChannelService(_storage.Object, NullLogger<ChannelService>.Instance);
        var again = new MapChannelSelection(fresh);
        await again.LoadAsync();
        Assert.Equal(["Alpha", "Gamma"], again.Checked);
    }

    [Fact]
    public async Task ANewOrJoinedChannel_StartsShown_EvenAfterOthersWereHidden()
    {
        var s = await LoadedAsync("Alpha", "Beta");
        await s.SetCheckedAsync("Alpha", false);
        await s.SetCheckedAsync("Beta", false);

        await _channels.JoinAsync([new ChannelConfig("Fresh", "AQ==")]);

        Assert.Equal(["Fresh"], s.Checked);
        Assert.True(s.IsChecked("Fresh"));
    }

    [Fact]
    public async Task ARemovedChannel_IsGone_AndStartsShownIfAddedAgain()
    {
        var s = await LoadedAsync("Alpha", "Beta");
        await s.SetCheckedAsync("Beta", false);

        await _channels.SaveAsync([Chan("Alpha")]);
        Assert.False(s.IsChecked("Beta"));

        await _channels.SaveAsync([Chan("Alpha"), Chan("Beta")]);
        Assert.Equal(["Alpha", "Beta"], s.Checked);
    }

    [Fact]
    public async Task ARenamedChannel_KeepsItsSetting_ShownOrNot()
    {
        var s = await LoadedAsync("Alpha", "Beta");
        await s.SetCheckedAsync("Beta", false);

        // The editor saves the stored record under its new name.
        await _channels.SaveAsync(_channels.Configs.Select(c => c.Name == "Beta" ? c with { Name = "Bravo" } : c).ToList(), ("Beta", "Bravo"));
        Assert.Equal(["Alpha"], s.Checked);
        Assert.False(s.IsChecked("Bravo"));

        await _channels.SaveAsync(_channels.Configs.Select(c => c.Name == "Alpha" ? c with { Name = "Alpha2" } : c).ToList(), ("Alpha", "Alpha2"));
        Assert.Equal(["Alpha2"], s.Checked);
    }

    [Fact]
    public async Task ARenameBeforeTheMapIsEverOpened_KeepsTheSetting()
    {
        // The old bug: the selection was read only when the Map tab first opened, so a rename before that lost it.
        await _channels.SaveAsync([Chan("Alpha"), Chan("Beta") with { ShowOnMap = false }]);
        await _channels.SaveAsync([Chan("Alpha"), Chan("Bravo") with { ShowOnMap = false }], ("Beta", "Bravo"));

        var s = Create();
        await s.LoadAsync();

        Assert.Equal(["Alpha"], s.Checked);
        Assert.False(s.IsChecked("Bravo"));
    }

    [Fact]
    public async Task ChangingTheBroadcastChannel_DoesNotTouchTheSelection()
    {
        var s = await LoadedAsync("Alpha", "Beta", "Gamma");
        await s.SetCheckedAsync("Gamma", false);

        await _channels.SetBroadcastAsync(1);
        await _channels.SetBroadcastAsync(0);
        await _channels.SetBroadcastAsync(null);

        Assert.Equal(["Alpha", "Beta"], s.Checked);
    }

    [Fact]
    public async Task ShowAll_ShowsEverything_AndSavesIt()
    {
        var s = await LoadedAsync("Alpha", "Beta");
        await s.SetCheckedAsync("Alpha", false);
        await s.SetCheckedAsync("Beta", false);
        Assert.Empty(s.Checked); // hiding everything is allowed

        await s.ShowAllAsync();

        Assert.Equal(["Alpha", "Beta"], s.Checked);
        Assert.All(Stored(), c => Assert.True(c.ShowOnMap));
    }

    [Fact]
    public async Task SendingToAnUncheckedChannel_ChecksIt_AndAnyOtherSendLeavesTheSelectionAlone()
    {
        var s = await LoadedAsync("Alpha", "Beta");
        await s.SetCheckedAsync("Beta", false);

        await s.EnsureCheckedAsync("Alpha"); // already shown: nothing changes
        Assert.Equal(["Alpha"], s.Checked);
        await s.EnsureCheckedAsync(null);
        await s.EnsureCheckedAsync("Nope"); // not a channel: ignored
        Assert.Equal(["Alpha"], s.Checked);

        await s.EnsureCheckedAsync("Beta");
        Assert.Equal(["Alpha", "Beta"], s.Checked);
    }

    [Fact]
    public async Task OnChanged_FiresWhenTheShownSetChanges_OnlyThen()
    {
        var s = await LoadedAsync("Alpha", "Beta");
        var raised = 0;
        s.OnChanged += () => raised++;

        await s.SetCheckedAsync("Alpha", false);
        await s.SetCheckedAsync("Alpha", false); // no change
        await s.ShowAllAsync();
        await s.ShowAllAsync();                  // no change
        await _channels.SetBroadcastAsync(0);    // a channel change that leaves the set alone

        Assert.Equal(2, raised);
    }

    [Fact]
    public async Task OnChanged_DoesNotFire_ForAReorderOrARename()
    {
        var s = await LoadedAsync("Alpha", "Beta", "Gamma");
        await s.SetCheckedAsync("Gamma", false);
        var raised = 0;
        s.OnChanged += () => raised++;

        await _channels.SaveAsync([_channels.Configs[1], _channels.Configs[0], _channels.Configs[2]]);
        await _channels.SaveAsync(_channels.Configs.Select(c => c.Name == "Alpha" ? c with { Name = "Alfa" } : c).ToList(), ("Alpha", "Alfa"));
        Assert.Equal(0, raised);

        await s.SetCheckedAsync("Alfa", false); // still noticed afterwards
        Assert.Equal(1, raised);
    }

    private const string ChannelStoreKey = "mesh_channels";
}
