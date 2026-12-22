using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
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
    public async Task AChannelSavedBeforeTheFieldsExisted_LoadsAsOnWithNoStartingPoint()
    {
        _store[Key] = """[{"Name":"A","Psk":"AQ==","PositionPrecision":13,"BroadcastPosition":false,"PositionRequests":false,"ShowOnMap":true}]""";
        await _channels.LoadAsync();
        var c = Assert.Single(_channels.Configs);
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
    public async Task Reorder_KeepsTheChoiceAndStartingPoint()
    {
        await _channels.SaveAsync([new("A", "AQ=="), new("B", Own)]);
        await _channels.SetHistoryChoiceAsync("B", false, 55);

        await _channels.SaveAsync([_channels.Configs[1], _channels.Configs[0]]);

        Assert.Equal(["B", "A"], _channels.Configs.Select(c => c.Name));
        Assert.False(_channels.Find("B")!.LoadHistory);
        Assert.Equal(55, _channels.Find("B")!.HistoryFromMs);
    }

    [Fact]
    public async Task MergeHistory_TakesTheStoredChoice_NotTheDraftsStaleCopy()
    {
        await _channels.SaveAsync([new("A", "AQ==")]);
        var draft = _channels.Find("A")! with { PositionRequests = true }; // opened with the switch on
        await _channels.SetHistoryChoiceAsync("A", false, 7); // flipped meanwhile

        var merged = ChannelService.MergeHistory(draft, _channels.Find("A"));
        await _channels.SaveAsync([merged]);

        Assert.True(_channels.Find("A")!.PositionRequests);
        Assert.False(_channels.Find("A")!.LoadHistory);
        Assert.Equal(7, _channels.Find("A")!.HistoryFromMs);
        Assert.Equal(draft, ChannelService.MergeHistory(draft, null));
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
    public async Task Rename_KeepsTheSwitch_AndClearsTheStartingPoint()
    {
        await _channels.SaveAsync([new("A", Own), new("B", Other)]);
        await _channels.SetHistoryChoiceAsync("A", false, 5);
        await _channels.SetHistoryChoiceAsync("B", true, 8);

        await _channels.SaveAsync([_channels.Find("A")! with { Name = "A2" }, _channels.Find("B")!], ("A", "A2"));

        var renamed = _channels.Find("A2")!;
        Assert.False(renamed.LoadHistory);
        Assert.Null(renamed.HistoryFromMs);
        Assert.Equal(8, _channels.Find("B")!.HistoryFromMs); // the other channel is untouched
    }

    [Fact]
    public async Task KeyChange_KeepsTheSwitch_AndClearsTheStartingPoint()
    {
        await _channels.SaveAsync([new("A", Own)]);
        await _channels.SetHistoryChoiceAsync("A", false, 5);

        await _channels.SaveAsync([_channels.Find("A")! with { Psk = Other }]);

        Assert.False(_channels.Find("A")!.LoadHistory);
        Assert.Null(_channels.Find("A")!.HistoryFromMs);
    }

    [Fact]
    public async Task ReplacingTheKeyFromAnInvite_KeepsTheSwitch_AndClearsTheStartingPoint()
    {
        await _channels.SaveAsync([new("A", Own)]);
        await _channels.SetHistoryChoiceAsync("A", false, 5);

        await _channels.JoinAsync([new ChannelConfig("A", Other)]);

        Assert.Equal(Other, _channels.Find("A")!.Psk);
        Assert.False(_channels.Find("A")!.LoadHistory);
        Assert.Null(_channels.Find("A")!.HistoryFromMs);
    }

    [Fact]
    public async Task AnInviteThatOnlyChangesPosition_KeepsTheStartingPoint()
    {
        await _channels.SaveAsync([new("A", Own)]);
        await _channels.SetHistoryChoiceAsync("A", false, 5);

        await _channels.JoinAsync([new ChannelConfig("A", Own, 13, false, true)]);

        Assert.True(_channels.Find("A")!.PositionRequests);
        Assert.Equal(5, _channels.Find("A")!.HistoryFromMs);
    }

    [Fact]
    public async Task ARenamedChannelThatIsAddedAgain_StartsWithTheDefaults()
    {
        await _channels.SaveAsync([new("A", Own), new("B", Other)]);
        await _channels.SetHistoryChoiceAsync("B", false, 5);

        await _channels.SaveAsync([_channels.Find("A")!]); // B removed
        await _channels.SaveAsync([_channels.Find("A")!, new("B", Other)]); // B added again

        Assert.True(_channels.Find("B")!.LoadHistory);
        Assert.Null(_channels.Find("B")!.HistoryFromMs);
    }
}
