using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Options;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// Channels for tests. <see cref="WithLongFast"/> starts with LongFast sharing position, the starting point most tests were written
/// against (the app's own default is "Default", position off). It sends Direct, as every channel at first; a test about <c>msh/</c>
/// puts its channels on Broadcast with <see cref="OnBroadcast"/> or, in a list it saves, <see cref="OnAir"/>.
/// </summary>
internal static class TestChannels
{
    /// <summary>Our NodeInfo has gone out in these channels (none given: LongFast), so nothing goes ahead of the first thing we send there.</summary>
    public static void AlreadyAnnounced(Mock<IStorageInterop> storage, MeshIdentityService identity, params MeshChannel[] channels)
    {
        if (channels.Length == 0) channels = [MeshChannel.FromBase64("LongFast", ChannelService.DefaultPsk)];
        var names = MessageRouterService.NamesOf(identity.GetAsync().GetAwaiter().GetResult());
        storage.Setup(s => s.GetItemAsync("mesh_participating")).ReturnsAsync("1");
        storage.Setup(s => s.GetItemAsync("mesh_channel_names")).ReturnsAsync(JsonSerializer.Serialize(channels.ToDictionary(MessageRouterService.ChannelId, _ => names)));
    }

    public static ChannelService WithLongFast(IStorageInterop storage) => new(storage, NullLogger<ChannelService>.Instance,
        Microsoft.Extensions.Options.Options.Create(new DefaultChannelOptions { Name = "LongFast", Psk = ChannelService.DefaultPsk, BroadcastPosition = true }));

    /// <summary>The user has chosen Broadcast in every channel there is (or the ones named), numbered by their place in the list.</summary>
    public static ChannelService OnBroadcast(this ChannelService channels, params string[] names)
    {
        channels.EnsureLoadedAsync().GetAwaiter().GetResult(); // or loading would undo it
        channels.SaveAsync(channels.Configs.Select((c, i) => names.Length == 0 || names.Contains(c.Name) ? c.OnAir(i) : c)).GetAwaiter().GetResult();
        return channels;
    }

    /// <summary>The channel with a number, and the user sending on Broadcast in it.</summary>
    public static ChannelConfig OnAir(this ChannelConfig channel, int number = 0) => channel with { Number = number, Mode = DeliveryMode.Broadcast };
}
