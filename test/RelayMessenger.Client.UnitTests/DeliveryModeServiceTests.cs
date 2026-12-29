using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class DeliveryModeServiceTests
{
    private sealed class MemoryStorage : IStorageInterop
    {
        public readonly Dictionary<string, string> Items = new();
        public Task<string?> GetItemAsync(string key) => Task.FromResult(Items.TryGetValue(key, out var v) ? v : null);
        public Task SetItemAsync(string key, string value) { Items[key] = value; return Task.CompletedTask; }
    }

    private readonly MemoryStorage _storage = new();
    private readonly NodeService _nodes = new(NullLogger<NodeService>.Instance);
    private readonly byte[] _peerKey = MeshCrypto.GenerateKeyPair().PublicKey;
    private uint Peer => MeshNodeNumber.FromPublicKey(_peerKey);

    private MeshIdentityService Identity() => new(_storage, NullLogger<MeshIdentityService>.Instance);

    private async Task<DeliveryModeService> CreateAsync(MeshIdentityService? identity = null)
    {
        identity ??= Identity();
        await identity.GetAsync();
        var s = new DeliveryModeService(_nodes, _storage, identity, NullLogger<DeliveryModeService>.Instance);
        await s.EnsureLoadedAsync();
        return s;
    }

    private void Seen(long ms = 1000)
    {
        _nodes.UpdateUser(new MeshUser(Peer, "P", "P", _peerKey, "", DateTime.UtcNow, ""), DateTime.UnixEpoch.AddMilliseconds(1));
        _nodes.NoteSeenOnWeb(Peer, _peerKey, ms);
    }

    [Fact]
    public async Task BeforeTheFirstText_ItIsBroadcast_AndDirectOnceTheyAreSeenWithTheKeyOnRecord()
    {
        var s = await CreateAsync();
        Assert.Equal(DeliveryMode.Broadcast, s.ModeOf(Peer)); // only ever seen on a radio: there is no other way
        Assert.False(_nodes.NoteSeenOnWeb(Peer, _peerKey, 1000)); // no key on record yet
        Assert.False(s.IsSeenOnWeb(Peer));
        Seen();
        Assert.True(s.IsSeenOnWeb(Peer));
        Assert.Equal(DeliveryMode.Direct, s.ModeOf(Peer));
    }

    [Fact]
    public async Task FromTheFirstTextOn_TheModeStays_WhenTheyShowUpOnTheWebApp_AlsoAfterAReload()
    {
        var identity = Identity();
        var s = await CreateAsync(identity);
        await s.KeepModeAsync(Peer, DeliveryMode.Broadcast);
        Seen();
        Assert.Equal(DeliveryMode.Broadcast, s.ModeOf(Peer));
        await s.KeepModeAsync(Peer, DeliveryMode.Direct); // a later text changes nothing
        Assert.Equal(DeliveryMode.Broadcast, (await CreateAsync(identity)).ModeOf(Peer));
    }

    [Fact]
    public async Task ADirectConversation_StaysDirect_WhenTheirKeyChanges()
    {
        var s = await CreateAsync();
        Seen(1000);
        await s.KeepModeAsync(Peer, DeliveryMode.Direct);
        _nodes.UpdateUser(new MeshUser(Peer, "P", "P", MeshCrypto.GenerateKeyPair().PublicKey, "", DateTime.UtcNow, ""), DateTime.UnixEpoch); // earlier key wins
        Assert.False(s.IsSeenOnWeb(Peer));
        Assert.Equal(DeliveryMode.Direct, s.ModeOf(Peer));
    }

    [Fact]
    public async Task TheUsersSwitch_HoldsUntilTheUserTurnsItAgain()
    {
        var identity = Identity();
        var s = await CreateAsync(identity);
        Seen();
        Assert.True(await s.SetModeAsync(Peer, DeliveryMode.Broadcast));
        _nodes.NoteSeenOnWeb(Peer, _peerKey, 500); // an earlier time, a web app seen again
        await s.KeepModeAsync(Peer, DeliveryMode.Direct);
        var reloaded = await CreateAsync(identity);
        Assert.Equal(DeliveryMode.Broadcast, reloaded.ModeOf(Peer));
        Assert.True(await reloaded.SetModeAsync(Peer, DeliveryMode.Direct));
        Assert.Equal(DeliveryMode.Direct, reloaded.ModeOf(Peer));
    }

    [Fact]
    public async Task Direct_IsRefused_ForSomeoneNeverSeenOnTheWebApp()
    {
        var s = await CreateAsync();
        Assert.False(await s.SetModeAsync(Peer, DeliveryMode.Direct));
        Assert.Equal(DeliveryMode.Broadcast, s.ModeOf(Peer));
    }

    [Fact]
    public async Task ThatTheirRadioKnowsUs_IsKept_UntilItSaysOtherwise()
    {
        var identity = Identity();
        var s = await CreateAsync(identity);
        Assert.False(s.KnowsUs(Peer));
        await s.NoteKnowsUsAsync(Peer, true);
        Assert.True((await CreateAsync(identity)).KnowsUs(Peer));
        await s.NoteKnowsUsAsync(Peer, false);
        Assert.False((await CreateAsync(identity)).KnowsUs(Peer));
        await s.NoteKnowsUsAsync(Peer, true);
        await identity.RegenerateAsync(); // nobody knows a new key
        Assert.False(s.KnowsUs(Peer));
    }

    /// <summary>What a test turns to see an entry of its own.</summary>
    private static async Task MarkAsync(DeliveryModeService s, uint peer) => await s.NoteKnowsUsAsync(peer, true);

    [Fact]
    public async Task TheStateIsPerOwnNode()
    {
        var first = Identity();
        var s = await CreateAsync(first);
        await MarkAsync(s, Peer);

        await first.RegenerateAsync(); // a new key is a new node: nothing carries over
        Assert.False(s.KnowsUs(Peer));
        await MarkAsync(s, Peer);
        await first.ImportPrivateKeyAsync(Convert.ToBase64String(MeshCrypto.GenerateKeyPair().PrivateKey));
        Assert.False(s.KnowsUs(Peer));
    }

    [Fact]
    public async Task AnOwnNodesEntries_ComeBack_WithItsKey()
    {
        var identity = Identity();
        var original = await identity.GetAsync();
        var s = await CreateAsync(identity);
        await MarkAsync(s, Peer);
        await identity.RegenerateAsync();
        Assert.False(s.KnowsUs(Peer));
        await identity.ImportPrivateKeyAsync(Convert.ToBase64String(original.PrivateKey));
        Assert.True(s.KnowsUs(Peer));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"x\":{\"y\":1}}")]
    [InlineData("[]")]
    [InlineData("{\"1\":{\"2\":{\"mode\":7}}}")]
    public async Task UnreadableData_MeansNoEntries_AndNeverThrows(string saved)
    {
        _storage.Items[DeliveryModeService.StorageKey] = saved;
        var s = await CreateAsync();
        Assert.False(s.KnowsUs(Peer));
        Assert.Empty(s.Requests);
    }

    [Fact]
    public async Task OnChanged_IsRaisedByAChange_AndNotByNoChange()
    {
        var s = await CreateAsync();
        var raised = 0;
        s.OnChanged += () => raised++;
        await MarkAsync(s, Peer);
        await MarkAsync(s, Peer);
        Assert.Equal(1, raised);
    }

    // ---- Requests ----

    [Fact]
    public async Task ARequestWaits_WithItsStart_AndItsKey_AfterAReload()
    {
        var identity = Identity();
        var s = await CreateAsync(identity);
        await s.SetWaitingAsync(Peer, 4000, _peerKey);

        var reloaded = await CreateAsync(identity);
        Assert.True(reloaded.IsWaiting(Peer));
        Assert.Equal(_peerKey, reloaded.WaitingKey(Peer));
        Assert.Equal(4000, reloaded.WaitingSinceMs(Peer));
        Assert.Equal([Peer], reloaded.WaitingPeers);
        Assert.Equal(new WaitingRequest(Peer, 4000), reloaded.Requests.Single());
    }

    [Fact]
    public async Task ARequestMadeByABroadcastText_HasNoKey()
    {
        var s = await CreateAsync();
        await s.SetWaitingAsync(Peer, 4000);
        Assert.True(s.IsWaiting(Peer));
        Assert.Null(s.WaitingKey(Peer));
    }

    [Fact]
    public async Task ALaterDirectText_FillsInTheKeyWhereThereIsNone()
    {
        var s = await CreateAsync();
        await s.SetWaitingAsync(Peer, 4000);
        Assert.True(await s.NoteWaitingKeyAsync(Peer, _peerKey));
        Assert.Equal(_peerKey, s.WaitingKey(Peer));
    }

    [Fact]
    public async Task ALaterDirectText_NeverReplacesADifferentKey_AndSaysItDoesNotFit()
    {
        var s = await CreateAsync();
        await s.SetWaitingAsync(Peer, 4000, _peerKey);
        var colliding = MeshCrypto.GenerateKeyPair().PublicKey;
        Assert.False(await s.NoteWaitingKeyAsync(Peer, colliding));
        Assert.False(await s.SetWaitingAsync(Peer, 4500, colliding));
        Assert.Equal(_peerKey, s.WaitingKey(Peer));
        Assert.True(await s.NoteWaitingKeyAsync(Peer, _peerKey));
    }

    [Fact]
    public async Task AKeyForARequestThatDoesNotWait_DoesNotFit()
    {
        var s = await CreateAsync();
        Assert.False(await s.NoteWaitingKeyAsync(Peer, _peerKey));
        Assert.False(s.IsWaiting(Peer));
    }

    [Fact]
    public async Task AWaitingRequest_KeepsItsEarliestStart_WhenMoreTextsJoin()
    {
        var s = await CreateAsync();
        await s.SetWaitingAsync(Peer, 4000);
        await s.SetWaitingAsync(Peer, 9000);
        await s.SetWaitingAsync(Peer, 2000); // history brings an older one
        Assert.Equal(2000, s.WaitingSinceMs(Peer));
    }

    [Fact]
    public async Task ClearingTheWaiting_RemovesTheMarkTheKeyAndTheStart()
    {
        var s = await CreateAsync();
        await s.SetWaitingAsync(Peer, 4000, _peerKey);
        await s.ClearWaitingAsync(Peer);
        Assert.False(s.IsWaiting(Peer));
        Assert.Null(s.WaitingKey(Peer));
        Assert.Null(s.WaitingSinceMs(Peer));
        Assert.Empty(s.Requests);
    }

    [Fact]
    public async Task ARequest_DoesNotChangeTheMode()
    {
        var s = await CreateAsync();
        await s.KeepModeAsync(Peer, DeliveryMode.Direct);
        await s.SetWaitingAsync(Peer, 4000, _peerKey);
        await s.ClearWaitingAsync(Peer);
        Assert.Equal(DeliveryMode.Direct, s.ModeOf(Peer));
    }

    // ---- Opened links ----

    [Fact]
    public async Task AnOpenedLink_KeepsItsToken_UntilTheFirstTextComesBack_ButStaysOpened()
    {
        var identity = Identity();
        var s = await CreateAsync(identity);
        var token = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        await s.MarkLinkOpenedAsync(Peer, token);

        var reloaded = await CreateAsync(identity);
        Assert.True(reloaded.LinkOpened(Peer));
        Assert.Equal(token, reloaded.InviteFor(Peer));

        await reloaded.ClearInviteAsync(Peer);
        Assert.Null(reloaded.InviteFor(Peer));
        Assert.True(reloaded.LinkOpened(Peer));
    }

    [Fact]
    public async Task OpeningALinkWithNoToken_KeepsTheTokenHeld()
    {
        var s = await CreateAsync();
        var token = new byte[16];
        token[0] = 9;
        await s.MarkLinkOpenedAsync(Peer, token);
        await s.MarkLinkOpenedAsync(Peer, null);
        Assert.Equal(token, s.InviteFor(Peer));
    }

    // ---- Forgetting ----

    [Fact]
    public async Task ForgettingAConversation_RemovesItsEntry_AndOnlyIts()
    {
        var identity = Identity();
        var s = await CreateAsync(identity);
        await s.KeepModeAsync(Peer, DeliveryMode.Direct);
        await s.SetWaitingAsync(Peer, 4000, _peerKey);
        await MarkAsync(s, 99);
        await s.ForgetAsync(Peer);

        var reloaded = await CreateAsync(identity);
        Assert.Equal(DeliveryMode.Broadcast, reloaded.ModeOf(Peer)); // the next conversation starts as any other
        Assert.False(reloaded.IsWaiting(Peer));
        Assert.True(reloaded.KnowsUs(99));
    }

    [Fact]
    public async Task ForgettingAll_RemovesEveryEntryOfThisNode()
    {
        var s = await CreateAsync();
        await MarkAsync(s, Peer);
        await MarkAsync(s, 99);
        await s.ForgetAllAsync();
        Assert.False(s.KnowsUs(Peer));
        Assert.False(s.KnowsUs(99));
    }
}
