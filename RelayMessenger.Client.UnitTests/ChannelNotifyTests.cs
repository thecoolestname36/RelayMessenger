using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The per-channel notification switch (<see cref="ChannelConfig.Notify"/>): a local choice that no save path resets.</summary>
public class ChannelNotifyTests
{
    private const string Key = "mesh_channels";
    private const string Own = "AAECAwQFBgcICQoLDA0ODw==";
    private const string Other = "AQIDBAUGBwgJCgsMDQ4PEA==";
    private readonly Dictionary<string, string> _store = new();
    private readonly ChannelService _channels;

    public ChannelNotifyTests()
    {
        var storage = new Mock<IStorageInterop>();
        storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => _store.GetValueOrDefault(k));
        storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { _store[k] = v; return Task.CompletedTask; });
        _channels = new ChannelService(storage.Object, NullLogger<ChannelService>.Instance);
    }

    private static ChannelConfig Muted(string name, string psk) => new(name, psk, Notify: false);

    [Fact]
    public void Default_IsOn() => Assert.True(new ChannelConfig("A", "AQ==").Notify);

    [Fact]
    public void AChannelSavedBeforeTheFieldExisted_LoadsAsOn()
    {
        var old = JsonSerializer.Deserialize<ChannelConfig>("""{"Name":"A","Psk":"AQ==","PositionPrecision":13,"BroadcastPosition":false,"PositionRequests":false,"ShowOnMap":true,"LoadHistory":true,"HistoryFromMs":null}""")!;
        Assert.True(old.Notify);
    }

    [Fact]
    public async Task StoredListWithoutTheField_LoadsOn()
    {
        _store[Key] = """[{"Name":"A","Psk":"AQ==","PositionPrecision":13,"BroadcastPosition":false,"PositionRequests":false}]""";
        await _channels.LoadAsync();
        Assert.True(Assert.Single(_channels.Configs).Notify);
    }

    [Fact]
    public async Task ASavedOffChoice_SurvivesAReload()
    {
        await _channels.SaveAsync([new("A", "AQ=="), Muted("B", Own)]);
        Assert.Equal([true, false], JsonSerializer.Deserialize<List<ChannelConfig>>(_store[Key])!.Select(c => c.Notify));

        await _channels.LoadAsync();
        Assert.False(_channels.Find("B")!.Notify);
        Assert.True(_channels.Find("A")!.Notify);
    }

    [Fact]
    public void AnInviteLink_NeverCarriesIt_AndALinkAlwaysParsesAsOn()
    {
        var on = new ChannelConfig("Hike", Own);
        var off = on with { Notify = false };
        Assert.Equal(ChannelLink.Encode(on), ChannelLink.Encode(off));

        Assert.True(ChannelLink.TryParse(ChannelLink.ShareUrl("https://x.test/", off), out var parsed, out var error), error);
        Assert.True(Assert.Single(parsed).Notify);
    }

    [Fact]
    public async Task JoiningAChannelWithANewKey_KeepsTheSavedChoice()
    {
        await _channels.SaveAsync([new("A", "AQ=="), Muted("Hike", Own)]);

        await _channels.JoinAsync([new ChannelConfig("Hike", Other)]); // a link: the same name with another key

        var hike = _channels.Find("Hike")!;
        Assert.Equal(Other, hike.Psk);
        Assert.False(hike.Notify);
    }

    [Fact]
    public async Task AnOfferThatSaysOff_DoesNotTurnASavedChannelOff()
    {
        await _channels.SaveAsync([new("A", "AQ=="), new("Hike", Own)]);

        await _channels.JoinAsync([Muted("Hike", Other)]);

        Assert.True(_channels.Find("Hike")!.Notify);
    }

    [Fact]
    public async Task ANewChannelFromAnInvite_StartsOn_EvenWhenTheOfferSaysOff()
    {
        await _channels.SaveAsync([new("A", "AQ==")]);

        await _channels.JoinAsync([Muted("Hike", Own)]);

        Assert.True(_channels.Find("Hike")!.Notify);
    }

    [Fact]
    public void ApplyOffer_KeepsTheSavedChoice()
    {
        var saved = Muted("Hike", Own);
        Assert.False(ChannelService.ApplyOffer(saved, new ChannelConfig("Hike", Other)).Notify);
        Assert.True(ChannelService.ApplyOffer(saved with { Notify = true }, Muted("Hike", Other)).Notify);
    }

    [Fact]
    public async Task EverySavePath_KeepsEachChannelsChoice()
    {
        await _channels.SaveAsync([Muted("A", "AQ=="), new("B", Own), Muted("C", Other)]);

        await _channels.MoveAsync(2, 0);                    // the order Save
        await _channels.SetBroadcastAsync(1);               // WithBroadcast and Normalize
        await _channels.SetShowOnMapAsync("C", false);
        await _channels.ShowAllOnMapAsync();
        await _channels.SetHistoryChoiceAsync("A", false, null);
        await _channels.SaveAsync(_channels.Configs.Select(c => c.Name == "B" ? c with { Name = "B2" } : c), ("B", "B2")); // a rename

        Assert.Equal(["C", "A", "B2"], _channels.Configs.Select(c => c.Name));
        Assert.Equal([false, false, true], _channels.Configs.Select(c => c.Notify));
        Assert.Equal([false, false, true], JsonSerializer.Deserialize<List<ChannelConfig>>(_store[Key])!.Select(c => c.Notify));
    }

    [Fact]
    public void TheHistoryMerge_LeavesTheDraftsChoice()
    {
        var stored = new ChannelConfig("A", "AQ==", LoadHistory: false, HistoryFromMs: 5, Notify: true);
        var draft = new ChannelConfig("A", "AQ==", Notify: false);

        var merged = ChannelService.MergeHistory(draft, stored);

        Assert.False(merged.Notify);
        Assert.False(merged.LoadHistory);
    }

    [Theory]
    [InlineData(true, true, false, false)]  // untouched in the editor: whatever is stored now wins
    [InlineData(true, true, true, true)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, true, false)]  // the editor flipped it: the draft wins
    [InlineData(true, false, false, true)]
    public void TheDraftVersusStoredRule_IsGenericAndAlsoServesTheNotifySwitch(bool draft, bool opened, bool stored, bool expected)
        => Assert.Equal(expected, ChannelService.MergeShowOnMap(draft, opened, stored));
}
