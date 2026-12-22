using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>A channel's notification switch no longer depends on any key.</summary>
public class ChannelNotifyTests
{
    private sealed class Storage : IStorageInterop
    {
        public Dictionary<string, string> Items { get; } = [];
        public Task<string?> GetItemAsync(string key) => Task.FromResult(Items.GetValueOrDefault(key));
        public Task SetItemAsync(string key, string value) { Items[key] = value; return Task.CompletedTask; }
    }

    [Fact]
    public async Task Notify_IsSavedAndReloaded_WithNoKey()
    {
        var storage = new Storage();
        var channels = new ChannelService(storage, NullLogger<ChannelService>.Instance);
        await channels.SaveAsync([new ChannelConfig("Hike", "AQ==")]);

        await channels.SetNotifyAsync("Hike", true);

        Assert.True(channels.Find("Hike")!.Notify);
        var reloaded = new ChannelService(storage, NullLogger<ChannelService>.Instance);
        await reloaded.LoadAsync();
        Assert.True(reloaded.Find("Hike")!.Notify);
        await reloaded.SetNotifyAsync("Hike", false);
        Assert.False(reloaded.Find("Hike")!.Notify);
    }

    [Fact]
    public async Task AnUnknownChannelOrNoChange_DoesNothing()
    {
        var channels = new ChannelService(new Storage(), NullLogger<ChannelService>.Instance);
        await channels.SaveAsync([new ChannelConfig("Hike", "AQ==")]);
        await channels.SetNotifyAsync("Nope", true);
        await channels.SetNotifyAsync("Hike", false);
        Assert.False(channels.Find("Hike")!.Notify);
    }
}
