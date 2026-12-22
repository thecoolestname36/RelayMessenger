using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>This device's contact-link token (docs/direct-delivery-plan.md, Link and QR code).</summary>
public class MeshIdentityContactTokenTests
{
    private sealed class MemoryStorage : IStorageInterop
    {
        public readonly Dictionary<string, string> Items = new();
        public Task<string?> GetItemAsync(string key) => Task.FromResult(Items.TryGetValue(key, out var v) ? v : null);
        public Task SetItemAsync(string key, string value) { Items[key] = value; return Task.CompletedTask; }
    }

    private static MeshIdentityService Service(MemoryStorage s) => new(s, NullLogger<MeshIdentityService>.Instance);

    [Fact]
    public async Task TheToken_Is16RandomBytes_MadeOnFirstUse_AndTheSameAfterwards()
    {
        var service = Service(new MemoryStorage());
        var first = await service.GetContactTokenAsync();
        Assert.Equal(ContactLink.TokenLength, first.Length);
        Assert.Equal(first, await service.GetContactTokenAsync());
        Assert.NotEqual(first, await Service(new MemoryStorage()).GetContactTokenAsync());
    }

    [Fact]
    public async Task TheToken_IsSavedOnTheDevice_AndNotInTheIdentityRecord()
    {
        var storage = new MemoryStorage();
        var token = await Service(storage).GetContactTokenAsync();
        Assert.Equal(token, await Service(storage).GetContactTokenAsync());

        var service = Service(storage);
        await service.GetAsync();
        Assert.DoesNotContain(Convert.ToBase64String(token), storage.Items["mesh_identity"]);
    }

    [Fact]
    public async Task NewLink_MakesAnotherToken_AndTheOldOneNoLongerMatches()
    {
        var service = Service(new MemoryStorage());
        var old = await service.GetContactTokenAsync();
        var fresh = await service.NewContactTokenAsync();
        Assert.NotEqual(old, fresh);
        Assert.Equal(fresh, await service.GetContactTokenAsync());
        Assert.True(await service.IsContactTokenAsync(fresh));
        Assert.False(await service.IsContactTokenAsync(old));
    }

    [Fact]
    public async Task ANewKey_AndAnImportedKey_GetANewToken()
    {
        var service = Service(new MemoryStorage());
        var t0 = await service.GetContactTokenAsync();
        await service.RegenerateAsync();
        var t1 = await service.GetContactTokenAsync();
        Assert.NotEqual(t0, t1);
        var key = (await service.GetAsync()).PrivateKey;
        await service.ImportPrivateKeyAsync(Convert.ToBase64String(key));
        Assert.NotEqual(t1, await service.GetContactTokenAsync());
    }

    [Fact]
    public async Task ARenameAndAnAnnounce_KeepTheToken()
    {
        var service = Service(new MemoryStorage());
        var t0 = await service.GetContactTokenAsync();
        await service.UpdateNamesAsync("New name", "NEW");
        Assert.Equal(t0, await service.GetContactTokenAsync());
    }

    [Theory]
    [InlineData("bad base64")]
    [InlineData("AAAA")]
    public async Task AnUnreadableSavedToken_IsReplaced(string saved)
    {
        var storage = new MemoryStorage();
        storage.Items["mesh_contact_token"] = saved;
        var token = await Service(storage).GetContactTokenAsync();
        Assert.Equal(ContactLink.TokenLength, token.Length);
    }

    [Fact]
    public async Task ANullOrWrongSizedCandidate_IsNotTheToken()
    {
        var service = Service(new MemoryStorage());
        Assert.False(await service.IsContactTokenAsync(null));
        Assert.False(await service.IsContactTokenAsync(new byte[4]));
    }

    [Fact]
    public async Task ConcurrentFirstUse_GivesOneToken()
    {
        var service = Service(new MemoryStorage());
        var tokens = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => service.GetContactTokenAsync()));
        Assert.All(tokens, t => Assert.Equal(tokens[0], t));
    }
}
