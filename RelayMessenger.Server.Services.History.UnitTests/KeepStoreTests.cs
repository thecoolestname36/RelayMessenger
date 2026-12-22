using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>The kept/lease half of <c>RelayStateStoreTests</c>, for <see cref="JsonKeepStore"/> and its <c>history.json</c>.</summary>
public sealed class KeepStoreTests : IDisposable
{
    private static readonly KeyedConversationId Fast = HistoryFixture.Fast;
    private static readonly KeyedConversationId Hiking = HistoryFixture.Hiking;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "keep-store-" + Guid.NewGuid().ToString("N"));
    private string Path_ => Path.Combine(_dir, "history.json");

    public KeepStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private JsonKeepStore Open() => new(Path_, NullLogger<JsonKeepStore>.Instance);

    private static string Key() => Person.New().Key;

    [Fact]
    public async Task MissingFile_IsEmpty()
    {
        var s = await Open().GetAsync();
        Assert.Empty(s.Kept);
        Assert.Empty(s.Leases);
        Assert.False(File.Exists(Path_)); // nothing is written until something changes
    }

    [Fact]
    public async Task AddKept_RoundTripsThroughTheFile()
    {
        var store = Open();
        Assert.True(await store.AddKeptAsync(Fast, "!0a0b0c0d", 1234));
        Assert.False(await store.AddKeptAsync(Fast, "!other", 5)); // already kept
        var again = await Open().GetAsync();
        var k = Assert.Single(again.Kept);
        Assert.Equal((Fast, "!0a0b0c0d", 1234L), (k.Conversation, k.By, k.AtMs));
        Assert.True(again.IsKept(Fast));
        Assert.True(again.IsStored(Fast));
        Assert.False(again.IsKept(Hiking));
    }

    [Fact]
    public async Task AChangeThatCannotBeSaved_ChangesNothing_AndCanBeTriedAgain()
    {
        var store = Open();
        var owner = Key();
        await store.AddLeaseAsync(Fast, owner, 1);
        Directory.CreateDirectory(Path_ + ".tmp"); // the write fails, as on a full disk
        await Assert.ThrowsAnyAsync<Exception>(() => store.RemoveLeasesAsync(null, owner));
        Assert.True((await store.GetAsync()).IsStored(Fast));

        Directory.Delete(Path_ + ".tmp");
        Assert.Single(await store.RemoveLeasesAsync(null, owner)); // still there to remove
        Assert.Empty((await Open().GetAsync()).Leases);
    }

    [Fact]
    public async Task AFileThatCannotBeRead_IsNotAnEmptyOne_AndIsReadOnceItCanBe()
    {
        // Empty would mean that nobody keeps anything: every stored packet would be purged, and the next change would overwrite the file.
        await Open().AddKeptAsync(Fast, "!a", 1);
        var store = Open();
        using (new FileStream(Path_, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => store.GetAsync());
            await Assert.ThrowsAnyAsync<IOException>(() => store.GetAsync()); // not once and then empty
            await Assert.ThrowsAnyAsync<IOException>(() => store.AddKeptAsync(Hiking, "!a", 2));
        }

        Assert.True((await store.GetAsync()).IsKept(Fast));
    }

    [Fact]
    public async Task AddKept_RejectsDirectConversations()
    {
        var store = Open();
        Assert.False(await store.AddKeptAsync(Person.Dm(Person.New(), Person.New()), "!a", 1));
        Assert.Empty((await store.GetAsync()).Kept);
    }

    [Fact]
    public async Task RemoveKept_RemovesAndPersists()
    {
        var store = Open();
        await store.AddKeptAsync(Fast, "!a", 1);
        await store.AddKeptAsync(Hiking, "!a", 2);
        Assert.True(await store.RemoveKeptAsync(Fast));
        Assert.False(await store.RemoveKeptAsync(Fast));
        var again = await Open().GetAsync();
        Assert.Equal([Hiking], again.Kept.Select(k => k.Conversation));
    }

    [Fact]
    public async Task Leases_RoundTrip_ForChannelsAndDms()
    {
        var a = Key(); var b = Key();
        var (me, peer, stranger) = (Person.New(), Person.New(), Person.New());
        var dm = Person.Dm(me, peer);
        var store = Open();
        Assert.True(await store.AddLeaseAsync(Fast, a, 10));
        Assert.False(await store.AddLeaseAsync(Fast, a, 11)); // already holds it
        Assert.True(await store.AddLeaseAsync(Fast, b, 12));
        Assert.True(await store.AddLeaseAsync(dm, a, 13));
        var s = await Open().GetAsync();
        Assert.Equal(3, s.Leases.Count);
        Assert.True(s.HasLease(Fast, a));
        Assert.True(s.HasLease(Fast, b));
        Assert.True(s.HasLease(dm, a));
        Assert.False(s.HasLease(dm, b));
        Assert.Equal(2, s.LeaseCount(a));
        Assert.Equal([Fast, dm], s.LeasesOf(a)); // sorted by text: "ch:" before "dm:"
        Assert.True(s.IsStored(dm));
        Assert.False(s.IsKept(Fast));
        Assert.Equal([dm], s.StoredDirects(peer.PublicKey));
        Assert.Equal([dm], s.StoredDirects(me.PublicKey));
        Assert.Empty(s.StoredDirects(stranger.PublicKey));
        Assert.True(s.IsBucketStored(dm.Bucket));                 // a stored DM owns its key pair...
        Assert.True(s.IsBucketStored(dm.Bucket.NodeBucket!));     // ...and the node pair of its two keys
        Assert.Equal([dm], s.StoredIn(dm.Bucket.NodeBucket!));
    }

    [Fact]
    public async Task RemoveLeases_ByConversationOwnerOrBoth_ReturnsWhatWentAndPersists()
    {
        var a = Key(); var b = Key();
        var store = Open();
        await store.AddLeaseAsync(Fast, a, 1); await store.AddLeaseAsync(Fast, b, 2); await store.AddLeaseAsync(Hiking, a, 3);
        Assert.Single(await store.RemoveLeasesAsync(Fast, a));
        Assert.Empty(await store.RemoveLeasesAsync(Fast, a));
        Assert.Single(await store.RemoveLeasesAsync(Fast, null));   // every owner of one conversation
        Assert.Single(await store.RemoveLeasesAsync(null, a));      // every conversation of one owner
        Assert.Empty((await Open().GetAsync()).Leases);
    }

    [Fact]
    public async Task OneKeyPerBucket_IsReportedByTheSnapshot()
    {
        var other = Chans.Sibling(Fast);
        var store = Open();
        await store.AddKeptAsync(Fast, "!a", 1);
        var s = await store.GetAsync();
        Assert.True(s.IsBucketTakenByAnotherKey(other));
        Assert.False(s.IsBucketTakenByAnotherKey(Fast));   // the same key is not "another"
        Assert.False(s.IsBucketTakenByAnotherKey(Hiking));
        Assert.True(s.IsBucketStored(Fast.Bucket));
        Assert.False(s.IsBucketStored(Hiking.Bucket));
    }

    [Fact]
    public async Task CorruptFile_IsMovedToBadAndStartsEmpty()
    {
        await File.WriteAllTextAsync(Path_, "{ not json");
        var s = await Open().GetAsync();
        Assert.Empty(s.Kept);
        Assert.True(File.Exists(Path_ + ".bad"));
        Assert.False(File.Exists(Path_));
    }

    [Fact]
    public async Task InvalidEntries_AreSkipped_AndValidOnesLoad()
    {
        var key = Key();
        var (a, b) = (Person.New(), Person.New());
        var dm = Person.Dm(a, b);
        var good = $$"""{ "channel": "LongFast", "hash": {{Fast.ChannelHash}}, "keyId": "{{Fast.KeyId}}", "by": "!a", "at": 5 }""";
        await File.WriteAllTextAsync(Path_, $$"""
            { "kept": [ {{good}},
                { "channel": "", "hash": 1, "keyId": "{{Fast.KeyId}}", "at": 1 },
                { "channel": "x", "hash": 999, "keyId": "{{Fast.KeyId}}", "at": 1 },
                { "channel": "NoKeyId", "hash": 3, "at": 1 },
                { "channel": "x", "hash": 1, "keyId": "not-hex", "at": 1 },
                "junk" ],
              "leases": [ { "dm": ["{{dm.KeyLo}}", "{{dm.KeyHi}}"], "ownerKey": "{{key}}", "at": 1 },
                { "dm": ["{{dm.KeyLo}}", "{{dm.KeyLo}}"], "ownerKey": "{{key}}", "at": 1 },
                { "dm": ["!00000100", "!00000200"], "ownerKey": "{{key}}", "at": 1 },
                { "dm": ["{{dm.KeyLo}}", "{{dm.KeyHi}}"], "ownerKey": "short", "at": 1 },
                { "channel": "LongFast", "hash": 8, "keyId": "{{Fast.KeyId}}", "ownerKey": "{{key}}", "at": 2 },
                { "channel": "LongFast", "hash": 8, "keyId": "{{Fast.KeyId}}", "ownerKey": "{{key}}", "at": 3 },
                42 ] }
            """);
        var s = await Open().GetAsync();
        Assert.Single(s.Kept);
        Assert.Equal(2, s.Leases.Count); // the dm, and one of the two identical channel leases
        Assert.True(s.HasLease(dm, key));
    }

    [Fact]
    public async Task ADmLease_IsWrittenByKeys_AndReadBack()
    {
        var (a, b) = (Person.New(), Person.New());
        var dm = Person.Dm(a, b);
        await Open().AddLeaseAsync(dm, a.Key, 7);
        var text = await File.ReadAllTextAsync(Path_);
        Assert.Contains(dm.KeyLo!, text);
        Assert.Contains(dm.KeyHi!, text);
        var read = Assert.Single((await Open().GetAsync()).Leases);
        Assert.Equal((dm, a.Key), (read.Conversation, read.OwnerKey));
    }

    [Fact]
    public async Task AKeptOnlyFile_Loads()
    {
        await File.WriteAllTextAsync(Path_, $$"""{ "kept": [ { "channel": "LongFast", "hash": {{Fast.ChannelHash}}, "keyId": "{{Fast.KeyId}}", "by": "!a", "at": 5 } ] }""");
        var s = await Open().GetAsync();
        Assert.Single(s.Kept);
        Assert.Empty(s.Leases);
    }

    [Fact]
    public async Task Save_LeavesNoTempFile_AndAnOldSnapshotNeverChanges()
    {
        var store = Open();
        var empty = await store.GetAsync();
        await store.AddKeptAsync(Fast, "!a", 1);
        Assert.False(File.Exists(Path_ + ".tmp"));
        Assert.True(File.Exists(Path_));
        Assert.Empty(empty.Kept);
        Assert.Single((await store.GetAsync()).Kept);
    }

    [Fact]
    public async Task NoPath_IsMemoryOnly()
    {
        var store = new JsonKeepStore(null, NullLogger<JsonKeepStore>.Instance);
        await store.AddKeptAsync(Fast, "!a", 1);
        Assert.Single((await store.GetAsync()).Kept);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task ConcurrentChanges_AreSafe()
    {
        var store = Open();
        var keys = Enumerable.Range(0, 8).Select(_ => Key()).ToArray();
        var peers = Enumerable.Range(0, 40).Select(_ => Person.Dm(Person.New(), Person.New())).ToArray();
        await Task.WhenAll(keys.Select(k => Task.Run(async () =>
        {
            for (var i = 0; i < 40; i++)
            {
                var c = peers[i];
                await store.AddLeaseAsync(c, k, i);
                if (i % 2 == 0) await store.RemoveLeasesAsync(c, k);
            }
        })));
        var s = await Open().GetAsync();
        Assert.Equal(8 * 20, s.Leases.Count);
        Assert.Equal(s.Leases.Count, (await store.GetAsync()).Leases.Count);
    }
}
