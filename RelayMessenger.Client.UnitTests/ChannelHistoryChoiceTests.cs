using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The saved "load history" switch and starting point of a channel (docs/history-switch-plan.md).</summary>
public class ChannelHistoryChoiceTests
{
    private const string Key = "mesh_channels";
    private const string Own = "AAECAwQFBgcICQoLDA0ODw==";
    private const string Other = "EBESExQVFhcYGRobHB0eHw==";
    private readonly Dictionary<string, string> _store = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly ChannelService _channels;

    public ChannelHistoryChoiceTests()
    {
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => _store.GetValueOrDefault(k));
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { _store[k] = v; return Task.CompletedTask; });
        _channels = new ChannelService(_storage.Object, NullLogger<ChannelService>.Instance);
    }

    private List<ChannelConfig> Saved() => JsonSerializer.Deserialize<List<ChannelConfig>>(_store[Key])!;

    [Fact]
    public void Default_LoadsHistory_WithNoStartingPoint()
    {
        var c = new ChannelConfig("A", "AQ==");
        Assert.True(c.LoadHistory);
        Assert.Null(c.HistoryFromMs);
    }

    [Fact]
    public async Task SetHistoryChoice_SavesAtOnce_RaisesEvents_AndIgnoresNoChangeAndUnknownNames()
    {
        await _channels.SaveAsync([new("A", "AQ=="), new("B", Own)]);
        var raised = 0;
        _channels.OnChannelsChanged += () => raised++;

        await _channels.SetHistoryChoiceAsync("B", false, null);
        await _channels.SetHistoryChoiceAsync("B", false, null);
        await _channels.SetHistoryChoiceAsync("Nope", false, null);

        Assert.Equal(1, raised);
        Assert.False(_channels.Find("B")!.LoadHistory);
        Assert.Equal([true, false], Saved().Select(c => c.LoadHistory));

        await _channels.SetHistoryChoiceAsync("B", true, 1234);
        Assert.Equal(2, raised);
        Assert.Equal([null, 1234L], Saved().Select(c => c.HistoryFromMs));
    }

    [Fact]
    public async Task TheChoice_IsSavedAndLoadedAgain()
    {
        await _channels.SaveAsync([new("A", "AQ=="), new("B", Own)]);
        await _channels.SetHistoryChoiceAsync("A", false, 99);

        var reloaded = new ChannelService(_storage.Object, NullLogger<ChannelService>.Instance);
        await reloaded.LoadAsync();

        Assert.False(reloaded.Find("A")!.LoadHistory);
        Assert.Equal(99, reloaded.Find("A")!.HistoryFromMs);
        Assert.True(reloaded.Find("B")!.LoadHistory);
    }

    [Fact]
    public async Task SetHistoryChoice_WhenStorageFails_StillAppliesForThisVisit()
    {
        await _channels.SaveAsync([new("A", "AQ==")]);
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).ThrowsAsync(new JSException("quota"));
        var raised = 0;
        _channels.OnChannelsChanged += () => raised++;

        await _channels.SetHistoryChoiceAsync("A", false, null);

        Assert.False(_channels.Find("A")!.LoadHistory);
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task SavingTheChannelsInAnotherOrder_KeepsTheChoiceAndStartingPoint()
    {
        await _channels.SaveAsync([new("A", "AQ=="), new("B", Own)]);
        await _channels.SetHistoryChoiceAsync("B", false, 55);

        await _channels.SaveAsync([_channels.Configs[1], _channels.Configs[0]]);

        Assert.Equal(["B", "A"], _channels.Configs.Select(c => c.Name));
        Assert.False(_channels.Find("B")!.LoadHistory);
        Assert.Equal(55, _channels.Find("B")!.HistoryFromMs);
    }

    [Fact]
    public async Task ADraftsSave_KeepsEverythingThatActsAtOnce_AsItIsNow()
    {
        await _channels.SaveAsync([new("A", Own)]);
        var draft = _channels.Find("A")! with { PositionRequests = true, PositionPrecision = 17, ShowOnMap = false }; // opened before the rest changed
        await _channels.SetHistoryChoiceAsync("A", false, 7);
        await _channels.SetNotifyAsync("A", true);
        await _channels.SetNumberAsync("A", 3);
        await _channels.SetModeAsync("A", DeliveryMode.Broadcast);

        await _channels.SaveAsync([ChannelService.MergeStored(draft, _channels.Find("A")!)]);

        Assert.Equal(new ChannelConfig("A", Own, 17, PositionRequests: true, ShowOnMap: false, LoadHistory: false, HistoryFromMs: 7, Notify: true, Number: 3, Mode: DeliveryMode.Broadcast), _channels.Find("A"));
    }

    [Fact]
    public async Task AReplacedChannel_StartsWithTheDefaults()
    {
        await _channels.SaveAsync([new("A", Own)]);
        await _channels.SetHistoryChoiceAsync("A", false, 5);

        await _channels.JoinAsync([new ChannelConfig("A", Other)], replace: true); // another key is another channel

        Assert.Equal(new ChannelConfig("A", Other), _channels.Find("A"));
    }

    [Fact]
    public async Task SavingAnUnchangedChannel_KeepsTheStartingPoint()
    {
        await _channels.SaveAsync([new("A", Own)]);
        await _channels.SetHistoryChoiceAsync("A", false, null);
        await _channels.SetHistoryChoiceAsync("A", true, 6);

        await _channels.SaveAsync([_channels.Find("A")! with { PositionRequests = true }]);

        Assert.Equal(6, _channels.Find("A")!.HistoryFromMs);
    }

    [Fact]
    public async Task AChannelThatIsAddedAgain_StartsWithTheDefaults()
    {
        await _channels.SaveAsync([new("A", Own), new("B", Other)]);
        await _channels.SetHistoryChoiceAsync("B", false, 5);

        await _channels.SaveAsync([_channels.Find("A")!]); // B removed
        await _channels.SaveAsync([_channels.Find("A")!, new("B", Other)]); // B added again

        Assert.True(_channels.Find("B")!.LoadHistory);
        Assert.Null(_channels.Find("B")!.HistoryFromMs);
    }
}
