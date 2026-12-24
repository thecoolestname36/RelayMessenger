using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>What the user chose for a channel on this device, which acts at once and is saved with it: here by the example of its notifications switch.</summary>
public class ChannelChoicesTests
{
    private const string Key = "mesh_channels";
    private const string Own = "AAECAwQFBgcICQoLDA0ODw==";
    private const string Other = "EBESExQVFhcYGRobHB0eHw==";
    private readonly Dictionary<string, string> _store = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly ChannelService _channels;

    public ChannelChoicesTests()
    {
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => _store.GetValueOrDefault(k));
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { _store[k] = v; return Task.CompletedTask; });
        _channels = new ChannelService(_storage.Object, NullLogger<ChannelService>.Instance);
    }

    private List<ChannelConfig> Saved() => JsonSerializer.Deserialize<List<ChannelConfig>>(_store[Key])!;

    [Fact]
    public async Task AChoice_SavesAtOnce_RaisesEvents_AndIgnoresNoChangeAndUnknownNames()
    {
        await _channels.SaveAsync([new("A", "AQ=="), new("B", Own)]);
        var raised = 0;
        _channels.OnChannelsChanged += () => raised++;

        await _channels.SetNotifyAsync("B", true);
        await _channels.SetNotifyAsync("B", true);
        await _channels.SetNotifyAsync("Nope", true);

        Assert.Equal(1, raised);
        Assert.Equal([false, true], Saved().Select(c => c.Notify));
        var reloaded = new ChannelService(_storage.Object, NullLogger<ChannelService>.Instance);
        await reloaded.LoadAsync();
        Assert.True(reloaded.Find("B")!.Notify);
    }

    [Fact]
    public async Task AChoice_WhenStorageFails_StillAppliesForThisVisit()
    {
        await _channels.SaveAsync([new("A", "AQ==")]);
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).ThrowsAsync(new JSException("quota"));
        var raised = 0;
        _channels.OnChannelsChanged += () => raised++;

        await _channels.SetNotifyAsync("A", true);

        Assert.True(_channels.Find("A")!.Notify);
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task ADraftsSave_KeepsEverythingThatActsAtOnce_AsItIsNow()
    {
        await _channels.SaveAsync([new("A", Own)]);
        var draft = _channels.Find("A")! with { PositionRequests = true, PositionPrecision = 17, ShowOnMap = false }; // opened before the rest changed
        await _channels.SetNotifyAsync("A", true);
        await _channels.SetNumberAsync("A", 3);
        await _channels.SetModeAsync("A", DeliveryMode.Broadcast);

        await _channels.SaveAsync([ChannelService.MergeStored(draft, _channels.Find("A")!)]);

        Assert.Equal(new ChannelConfig("A", Own, 17, PositionRequests: true, ShowOnMap: false, Notify: true, Number: 3, Mode: DeliveryMode.Broadcast), _channels.Find("A"));
    }

    [Fact]
    public async Task AReplacedChannel_AndOneThatIsAddedAgain_StartWithTheDefaults()
    {
        await _channels.SaveAsync([new("A", Own), new("B", Other)]);
        await _channels.SetNotifyAsync("A", true);
        await _channels.SetNotifyAsync("B", true);

        await _channels.JoinAsync([new ChannelConfig("A", Other)], replace: true); // another key is another channel
        await _channels.SaveAsync([_channels.Find("A")!]); // B removed
        await _channels.SaveAsync([_channels.Find("A")!, new("B", Other)]); // and added again

        Assert.Equal([new ChannelConfig("A", Other), new ChannelConfig("B", Other)], _channels.Configs);
    }
}
