using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Options;
using RelayMessenger.Client.Services;

namespace RelayMessenger.Client.UnitTests;

/// <summary>A <see cref="ChannelService"/> that starts with LongFast sharing position, the starting point most tests were written against (the app's own default is "Default", position off).</summary>
internal static class TestChannels
{
    /// <summary>Marks the browser as already taking part in the mesh, so its sends are not preceded by the first-send NodeInfo.</summary>
    public static void AlreadyParticipating(Mock<IStorageInterop> storage) => storage.Setup(s => s.GetItemAsync("mesh_participating")).ReturnsAsync("1");

    public static ChannelService WithLongFast(IStorageInterop storage) => new(storage, NullLogger<ChannelService>.Instance,
        Microsoft.Extensions.Options.Options.Create(new DefaultChannelOptions { Name = "LongFast", Psk = ChannelService.DefaultPsk, BroadcastPosition = true }));
}
