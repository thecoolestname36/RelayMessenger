using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The node number follows the public key (firmware 2.8: crc32(public_key)), so restoring a key restores the node.</summary>
public class MeshIdentityServiceTests
{
    private sealed class MemoryStorage : IStorageInterop
    {
        public readonly Dictionary<string, string> Items = new();
        public Task<string?> GetItemAsync(string key) => Task.FromResult(Items.TryGetValue(key, out var v) ? v : null);
        public Task SetItemAsync(string key, string value) { Items[key] = value; return Task.CompletedTask; }
    }

    private static MeshIdentityService Service(MemoryStorage storage) => new(storage, NullLogger<MeshIdentityService>.Instance);

    [Fact]
    public async Task NewAndRegeneratedIdentities_TakeTheirNodeNumberFromTheKey()
    {
        var service = Service(new MemoryStorage());
        var first = await service.GetAsync();
        Assert.Equal(MeshNodeNumber.FromPublicKey(first.PublicKey), first.NodeNum);

        var second = await service.RegenerateAsync();
        Assert.Equal(MeshNodeNumber.FromPublicKey(second.PublicKey), second.NodeNum);
        Assert.NotEqual(first.NodeNum, second.NodeNum);
    }

    [Fact]
    public async Task RestoringASavedKey_OnAnotherDevice_RestoresTheNodeNumber_AndKeepsThatDevicesNames()
    {
        var original = await Service(new MemoryStorage()).GetAsync();

        var otherDevice = Service(new MemoryStorage());
        var before = await otherDevice.GetAsync();
        await otherDevice.UpdateNamesAsync("Phone", "PHN");
        var raised = 0;
        otherDevice.OnIdentityChanged += () => raised++;

        var restored = await otherDevice.ImportPrivateKeyAsync(Convert.ToBase64String(original.PrivateKey));

        Assert.NotEqual(before.NodeNum, restored.NodeNum);
        Assert.Equal(original.NodeNum, restored.NodeNum);
        Assert.Equal(original.PublicKey, restored.PublicKey);
        Assert.Equal(("Phone", "PHN"), (restored.LongName, restored.ShortName));
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task TheSavedIdentity_IsOnlyThePrivateKeyAndNames_AndReloadsAsTheSameNode()
    {
        var storage = new MemoryStorage();
        var created = await Service(storage).GetAsync();

        var saved = System.Text.Json.JsonDocument.Parse(storage.Items["mesh_identity"]).RootElement;
        Assert.Equal(["LongName", "PrivateKey", "ShortName"], saved.EnumerateObject().Select(p => p.Name).Order().ToArray());

        var reloaded = await Service(storage).GetAsync();
        Assert.Equal(created.NodeNum, reloaded.NodeNum);
        Assert.Equal(created.PublicKey, reloaded.PublicKey);
        Assert.Equal(MeshNodeNumber.FromPublicKey(MeshCrypto.PublicKeyFromPrivate(reloaded.PrivateKey)), reloaded.NodeNum);
    }

    /// <summary>A radio's name fields hold 39 and 4 bytes. One byte more and it drops the whole NodeInfo, our key with it.</summary>
    [Theory]
    [InlineData("ééééééééééééééééééé", "🏕", true)]     // 38 and 4 bytes
    [InlineData("éééééééééééééééééééé", "AB", false)]   // 20 characters, 40 bytes
    [InlineData("Camp", "🏕A", false)]                  // 2 characters, 5 bytes
    [InlineData("Ca\nmp", "AB", false)]
    [InlineData("", "AB", false)]
    [InlineData("Camp", " ", false)]
    public async Task Names_AreLimitedInBytes(string longName, string shortName, bool fits)
    {
        var identity = new MeshIdentityService(new Mock<IStorageInterop>().Object, NullLogger<MeshIdentityService>.Instance);
        if (fits) Assert.Equal((longName, shortName), (await identity.UpdateNamesAsync(longName, shortName)) is var me ? (me.LongName, me.ShortName) : default);
        else await Assert.ThrowsAsync<ArgumentException>(() => identity.UpdateNamesAsync(longName, shortName));
    }

    [Theory]
    [InlineData("Relay 63da", "63da", true)]
    [InlineData("Ryan", "63da", false)]
    [InlineData("Relay 63da", "RY", false)]
    [InlineData("Relay race", "race", false)]
    public void HasDefaultName_IsTheNameTheAppMadeUp(string longName, string shortName, bool expected)
        => Assert.Equal(expected, MeshIdentityService.HasDefaultName(MeshPacketCodecTests.NewIdentity() with { LongName = longName, ShortName = shortName }));

    [Theory]
    [InlineData("Ryan", "Ryan")]
    [InlineData("Christina", "Chri")]
    [InlineData("  Ann  Lee ", "AL")]
    [InlineData("\u042e\u043b\u0438\u044f", "\u042e\u043b")] // two bytes a letter
    [InlineData("\U0001F468\u200D\U0001F469\u200D\U0001F467", null)] // one emoji of 18 bytes
    public void ShortNameFor_FitsInFourBytes(string longName, string? expected) => Assert.Equal(expected, MeshIdentityService.ShortNameFor(longName));
}
