using Meshtastic.Protobufs;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The saved node database (docs/history-plan.md section 8): persistence, key rule, removal floor, clean/reset.</summary>
public class NodeDatabaseTests
{
    private sealed class MemoryStorage : IStorageInterop
    {
        public readonly Dictionary<string, string> Items = new();
        public Task<string?> GetItemAsync(string key) => Task.FromResult(Items.TryGetValue(key, out var v) ? v : null);
        public int Sets;
        public Task SetItemAsync(string key, string value) { Sets++; Items[key] = value; return Task.CompletedTask; }
    }

    // Whole milliseconds, so values survive the saved form exactly.
    private static readonly DateTime T0 = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static DateTime At(int seconds) => T0.AddSeconds(seconds);
    private static byte[] Key(byte b) => Enumerable.Repeat(b, 32).ToArray();

    private static NodeService New(MemoryStorage? storage = null, DateTime? now = null)
    {
        var s = new NodeService(NullLogger<NodeService>.Instance, storage);
        if (now is { } n) s.RelayNow = () => n;
        return s;
    }

    private static MeshUser User(uint num, byte[]? key, DateTime heard, string name = "") => new(num, name, name.Length > 0 ? name[..Math.Min(4, name.Length)] : "", key, "HeltecV3", heard, "Client");

    private static NodeStateModel Pos(uint id, double lat, double lon, DateTime t) => new() { Id = id, Latitude = lat, Longitude = lon, LastSeen = t, Timestamp = t, AltitudeMeters = 12, Region = "US", GatewayId = "!gw" };

    [Fact]
    public void PinChannel_IsTheNewestAmongTheChannelsWeHave_AndNullWithoutAPin()
    {
        var svc = New(now: At(1000));
        svc.UpdateLocalNodeList(Pos(10, 45.1, -93.1, At(1)), "Old", At(1));
        svc.UpdateLocalNodeList(Pos(10, 45.2, -93.2, At(2)), "New", At(2));
        svc.UpdateLocalNodeList(Pos(10, 45.3, -93.3, At(3)), "Removed", At(3));
        svc.UpdateLocalNodeList(Pos(11, 45.4, -93.4, At(4)), null, At(4)); // a direct message: no channel

        Assert.Equal("New", svc.GetPinChannel(10, ["Old", "New"]));
        Assert.Null(svc.GetPinChannel(10, ["Another"]));
        Assert.Null(svc.GetPinChannel(11, ["Old", "New", "Removed"]));
    }

    // ---- Persistence ----

    [Fact]
    public async Task RoundTrip_RestoresUsersPositionsKeysWaypointsAndFloors()
    {
        var storage = new MemoryStorage();
        var a = New(storage, At(1000));
        a.UpdateUser(User(10, Key(1), At(5), "Alice"), At(5));
        a.UpdateUser(User(10, Key(2), At(9), "Alice"), At(9)); // mismatch
        a.UpdateLocalNodeList(Pos(10, 45.5, -93.25, At(6)), "LongFast", At(6));
        a.UpdateLocalNodeList(Pos(10, 45.6, -93.3, At(8)), "Other", At(8));
        a.UpdateWaypoint(new MeshWaypoint(77, 10, 45.1, -93.1, "Camp", "Here", 0x1F4CD, null, At(7), 0, "LongFast"), At(1000), At(7));
        a.UpdateUser(User(11, Key(3), At(5), "Bob"), At(5));
        a.RemoveNode(11);
        await a.SaveNowAsync();

        var b = New(storage, At(2000));
        await b.LoadAsync();

        Assert.Equal("Alice", b.GetUser(10)!.LongName);
        Assert.Equal(Key(1), b.GetPublicKey(10));
        Assert.True(b.HasKeyMismatch(10));
        Assert.Equal(Key(2), b.GetOfferedKey(10));
        Assert.Equal(45.6, b.GetNodes().Single(n => n.Id == 10).Latitude); // newest across channels
        Assert.Equal(45.5, b.GetNodesOnChannels(["LongFast"]).Select(p => p.Node).Single().Latitude);
        Assert.Equal(-93.3, b.GetNodesOnChannels(["Other"]).Select(p => p.Node).Single().Longitude);
        Assert.Equal("Camp", b.GetWaypoint(77)!.Name);
        Assert.Null(b.GetUser(11));
        b.UpdateUser(User(11, Key(3), At(5), "Bob"), At(5)); // before the removal: still ignored after a reload
        Assert.Null(b.GetUser(11));
        Assert.Equal(At(9), b.GetLastHeard(10));
    }

    [Fact]
    public async Task Flush_SavesAtOnceWhenChanged_AndDoesNothingWhenClean()
    {
        var storage = new MemoryStorage();
        var svc = New(storage, At(1000));
        svc.SaveDelay = TimeSpan.FromMinutes(5); // the timer would not fire within this test
        await svc.FlushAsync();
        Assert.Equal(0, storage.Sets); // nothing changed

        svc.UpdateUser(User(10, Key(1), At(5), "Alice"), At(5));
        Assert.Equal(0, storage.Sets); // waiting for the timer
        await svc.FlushAsync();
        Assert.Equal(1, storage.Sets);
        await svc.FlushAsync();
        Assert.Equal(1, storage.Sets); // clean again

        var b = New(storage);
        await b.LoadAsync();
        Assert.Equal("Alice", b.GetUser(10)!.LongName);
    }

    [Fact]
    public async Task Flush_AfterAFailedSave_TriesAgain()
    {
        var storage = new Mock<IStorageInterop>();
        var fail = true;
        var saved = 0;
        storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
        storage.Setup(s => s.SetItemAsync("node_db", It.IsAny<string>())).Returns(() =>
        {
            if (fail) throw new InvalidOperationException("quota");
            saved++;
            return Task.CompletedTask;
        });
        var svc = new NodeService(NullLogger<NodeService>.Instance, storage.Object) { SaveDelay = TimeSpan.FromMinutes(5) };
        svc.UpdateUser(User(10, Key(1), At(5), "Alice"), At(5));
        await svc.FlushAsync();
        Assert.Equal(0, saved);
        fail = false;
        await svc.FlushAsync();
        Assert.Equal(1, saved);
    }

    [Fact]
    public async Task PageHide_SavesTheNodesAndTheMessages_TogetherAndOnlyWhatChanged()
    {
        var storage = new MemoryStorage();
        var nodes = New(storage, At(1000));
        nodes.SaveDelay = TimeSpan.FromMinutes(5);
        var store = new FakeMessageStore();
        var archive = new MessageArchive(store, storage) { WriteDelay = TimeSpan.FromMinutes(5) };
        archive.AddPageHideFlush(nodes.FlushAsync);
        await archive.LoadAsync();
        Assert.NotNull(store.Hidden); // the archive registered its page-hide hook

        nodes.UpdateUser(User(10, Key(1), At(5), "Alice"), At(5));
        archive.Save(new ChatMessage(1, 10, 0xFFFFFFFF, "Alice", "hi", "LongFast", false, false, At(6)), pending: false);
        Assert.Empty(store.Rows);
        Assert.False(storage.Items.ContainsKey("node_db"));

        await store.Hidden!();

        Assert.Single(store.Rows);
        var reloaded = New(storage);
        await reloaded.LoadAsync();
        Assert.Equal("Alice", reloaded.GetUser(10)!.LongName);
        var sets = storage.Sets;
        await store.Hidden!(); // nothing changed since: no second node save
        Assert.Equal(sets, storage.Sets);
    }

    [Fact]
    public async Task PageHide_AFailingCallback_DoesNotStopTheOthers_OrTheArchiveFlush()
    {
        var storage = new MemoryStorage();
        var store = new FakeMessageStore();
        var archive = new MessageArchive(store, storage) { WriteDelay = TimeSpan.FromMinutes(5) };
        var ran = false;
        archive.AddPageHideFlush(() => throw new InvalidOperationException("boom"));
        archive.AddPageHideFlush(() => { ran = true; return Task.CompletedTask; });
        await archive.LoadAsync();
        archive.Save(new ChatMessage(1, 10, 0xFFFFFFFF, "Alice", "hi", "LongFast", false, false, At(6)), pending: false);
        await store.Hidden!();
        Assert.True(ran);
        Assert.Single(store.Rows);
    }

    [Fact]
    public async Task Load_UnknownVersionOrCorruptJson_StartsEmpty()
    {
        var storage = new MemoryStorage();
        storage.Items["node_db"] = "{\"version\":99,\"nodes\":[{\"num\":5,\"longName\":\"X\",\"userAtMs\":1}]}";
        var a = New(storage);
        await a.LoadAsync();
        Assert.Empty(a.GetUsers());

        storage.Items["node_db"] = "not json{";
        var b = New(storage);
        await b.LoadAsync();
        Assert.Empty(b.GetUsers());
    }

    [Fact]
    public async Task Save_WritesVersionedJson_AndIsThrottled()
    {
        var storage = new Mock<IStorageInterop>();
        var writes = 0;
        storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
        storage.Setup(s => s.SetItemAsync("node_db", It.Is<string>(j => j.Contains("\"version\":1")))).Returns(() => { writes++; return Task.CompletedTask; });
        var svc = new NodeService(NullLogger<NodeService>.Instance, storage.Object) { SaveDelay = TimeSpan.FromMilliseconds(50) };
        for (uint i = 1; i <= 20; i++) svc.UpdateUser(User(i, null, At((int)i), "N" + i), At((int)i));
        await Task.Delay(400);
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task TimedSave_LetsTheBrowserWork_AndAPageHideInBetweenSavesEverything()
    {
        var storage = new MemoryStorage();
        var svc = New(storage, At(1000));
        var yielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        svc.SaveDelay = TimeSpan.FromMilliseconds(1);
        svc.SaveSlice = TimeSpan.Zero; // stops before every node
        svc.YieldToBrowser = () => { yielded.TrySetResult(); return resume.Task; };
        svc.UpdateUser(User(10, Key(1), At(5), "Alice"), At(5));
        await yielded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, storage.Sets); // the timed save is between slices

        svc.UpdateUser(User(11, Key(2), At(6), "Bob"), At(6));
        await svc.FlushAsync(); // the page hides now
        Assert.Equal(1, storage.Sets);

        svc.SaveDelay = TimeSpan.FromMinutes(5);
        resume.SetResult();
        await Task.Delay(100);
        Assert.Equal(1, storage.Sets); // the older save gave up: it would have written the database without Bob
        var b = New(storage);
        await b.LoadAsync();
        Assert.Equal(["Alice", "Bob"], b.GetUsers().Select(u => u.LongName).Order());
    }

    [Fact]
    public async Task TimedSave_InSlices_WritesEveryNode_AndChangesMadeMeanwhile()
    {
        var storage = new MemoryStorage();
        var svc = New(storage, At(1000));
        svc.SaveDelay = TimeSpan.FromMilliseconds(1);
        svc.SaveSlice = TimeSpan.FromTicks(1);
        var late = 0;
        svc.YieldToBrowser = () =>
        {
            if (Interlocked.Exchange(ref late, 1) == 0) svc.UpdateUser(User(1, null, At(500), "Renamed"), At(500)); // already written by this save
            return Task.CompletedTask;
        };
        for (uint i = 1; i <= 50; i++) svc.UpdateUser(User(i, null, At((int)i), "N" + i), At((int)i));
        var until = DateTime.UtcNow.AddSeconds(10);
        // A save may start before all 50 are in (the delay is 1 ms): wait for the one that has the last of them and the rename.
        bool Written() => storage.Items.GetValueOrDefault("node_db") is { } db && db.Contains("Renamed") && db.Contains("\"N50\"");
        while (DateTime.UtcNow < until && !Written()) await Task.Delay(10);

        var b = New(storage);
        await b.LoadAsync();
        Assert.Equal(50, b.GetUsers().Count);
        Assert.Equal("Renamed", b.GetUser(1)!.LongName);
    }

    [Fact]
    public async Task Save_WritesAgainWhatChangedSinceTheLastSave_AndDropsWhatWent()
    {
        var storage = new MemoryStorage();
        var svc = New(storage, At(1000));
        svc.UpdateUser(User(10, Key(1), At(5), "Alice"), At(5));
        svc.UpdateUser(User(11, Key(2), At(5), "Bob"), At(5));
        svc.UpdateLocalNodeList(Pos(10, 45.5, -93.25, At(6)), "LongFast", At(6));
        await svc.SaveNowAsync();
        svc.UpdateLocalNodeList(Pos(10, 46.5, -94.25, At(7)), "LongFast", At(7)); // only a channel position and the newest one
        svc.RenameChannel("LongFast", "Renamed");
        svc.RemoveNode(11);
        await svc.SaveNowAsync();

        var b = New(storage);
        await b.LoadAsync();
        Assert.Equal(46.5, b.GetNodesOnChannels(["Renamed"]).Select(p => p.Node).Single().Latitude);
        Assert.Empty(b.GetNodesOnChannels(["LongFast"]).Select(p => p.Node));
        Assert.Null(b.GetUser(11));
        Assert.Equal("Alice", b.GetUser(10)!.LongName);
    }

    [Fact]
    public async Task Cap_DropsTheLongestUnheardFirst()
    {
        var storage = new MemoryStorage();
        var svc = New(storage, At(100000));
        for (uint i = 1; i <= NodeService.MaxRecords + 25; i++) svc.UpdateUser(User(i, null, At((int)i), "N" + i), At((int)i));
        await svc.SaveNowAsync();

        var reloaded = New(storage);
        await reloaded.LoadAsync();
        Assert.Equal(NodeService.MaxRecords, reloaded.GetUsers().Count);
        Assert.Null(reloaded.GetUser(1));
        Assert.Null(reloaded.GetUser(25));
        Assert.NotNull(reloaded.GetUser(26));
        Assert.NotNull(reloaded.GetUser(NodeService.MaxRecords + 25));
    }

    /// <summary>A Direct contact is never heard on the mesh, so by "last heard" it went first, and its pinned key with it.</summary>
    [Fact]
    public async Task Cap_NeverDropsSomeoneTheUserTalksWith()
    {
        var storage = new MemoryStorage();
        var svc = New(storage, At(100000));
        var friend = RelayMessenger.Shared.MeshNodeNumber.FromPublicKey(Key(7));
        svc.RecordContact(friend, Key(7), "Direct friend", "DF", 1);
        for (uint i = 1; i <= NodeService.MaxRecords + 5; i++) svc.UpdateUser(User(i, null, At((int)i), "N" + i), At((int)i));

        svc.Contacts = () => null;      // the saved messages are not back yet: nobody is dropped on a guess
        await svc.SaveNowAsync();
        Assert.NotNull(svc.GetUser(1));

        svc.Contacts = () => [friend];
        await svc.SaveNowAsync();
        Assert.Equal(Key(7), svc.GetPublicKey(friend));
        Assert.Null(svc.GetUser(1));
        Assert.Equal(NodeService.MaxRecords + 1, svc.GetUsers().Count);
    }

    [Fact]
    public void AFloodOfWaypoints_PushesOutItsOwn()
    {
        var svc = New(now: At(1000));
        svc.UpdateWaypoint(new MeshWaypoint(1, 10, 45, -93, "Camp", "", 0, null, At(1)));
        for (uint i = 0; i < NodeService.MaxWaypoints + 50; i++) svc.UpdateWaypoint(new MeshWaypoint(100 + i, 99, 45, -93, "x", "", 0, null, At(2 + (int)i)));

        Assert.Equal(NodeService.MaxWaypoints, svc.GetWaypoints().Count);
        Assert.NotNull(svc.GetWaypoint(1));
        Assert.Null(svc.GetWaypoint(100));
        Assert.NotNull(svc.GetWaypoint(100 + NodeService.MaxWaypoints + 49));
    }

    [Fact]
    public void ReceivedNames_AreCutToWhatARadioHolds_AndKeepNoControlCharacters()
    {
        var svc = New(now: At(1000));
        svc.UpdateUser(new MeshUser(5, new string('é', 300), "🏕🏕", null, "X", At(1)), At(1));
        Assert.Equal(new string('é', 19), svc.GetUser(5)!.LongName); // 38 bytes: the 20th would need two more
        Assert.Equal("🏕", svc.GetUser(5)!.ShortName);
        svc.UpdateUser(new MeshUser(5, "A\nB", "", null, "X", At(2)), At(2));
        Assert.Equal("AB", svc.GetUser(5)!.LongName);
    }

    /// <summary>A database saved by an earlier release may hold a place that does not exist.</summary>
    [Fact]
    public async Task ASavedPlaceThatDoesNotExist_IsNotLoaded()
    {
        var storage = new MemoryStorage();
        await storage.SetItemAsync("node_db", """{"version":1,"nodes":[{"num":5,"positions":[{"lat":95.5,"lon":10,"seenMs":1,"timeMs":1}]}],"waypoints":[{"id":7,"from":5,"lat":95.5,"lon":10,"name":"Broken","receivedMs":1},{"id":8,"from":5,"lat":45.5,"lon":10,"name":"Fine","receivedMs":1}]}""");
        var svc = New(storage);
        await svc.LoadAsync();
        Assert.Empty(svc.GetNodes());
        Assert.Equal("Fine", Assert.Single(svc.GetWaypoints()).Name);
    }

    [Fact]
    public async Task Cap_NeverDropsRemovalRecords_SoReplaysCannotBringARemovedNodeBack()
    {
        var storage = new MemoryStorage();
        var svc = New(storage, At(10));
        svc.UpdateUser(User(1, Key(1), At(5), "Gone"), At(5));
        svc.RemoveNode(1); // removed at At(10): unheard longer than any node below
        svc.RelayNow = () => At(100000);
        for (uint i = 100; i < 100 + NodeService.MaxRecords + 5; i++) svc.UpdateUser(User(i, null, At((int)i), "N" + i), At((int)i));
        await svc.SaveNowAsync();

        var reloaded = New(storage, At(200000));
        await reloaded.LoadAsync();
        Assert.Equal(NodeService.MaxRecords, reloaded.GetUsers().Count);
        reloaded.UpdateUser(User(1, Key(1), At(5), "Gone"), At(5)); // replayed from before the removal
        Assert.Null(reloaded.GetUser(1));
        reloaded.UpdateUser(User(1, Key(1), At(150000), "Back"), At(150000)); // heard again: back, as on Android
        Assert.Equal("Back", reloaded.GetUser(1)!.LongName);
    }

    // ---- Firmware 2.8 renumbering (Android: same-key presentations reconciled) ----

    private const uint OldNum = 0x1234_5678;
    private static uint Canonical(byte[] key) => MeshNodeNumber.FromPublicKey(key);

    [Fact]
    public void Renumber_NewNumberAfterTheOld_ReplacesIt_AndTheOldNumbersReplaysAreIgnored()
    {
        var key = Key(7);
        var svc = New(now: At(1000));
        svc.UpdateUser(User(OldNum, key, At(5), "Radio"), At(5));
        svc.UpdateLocalNodeList(Pos(OldNum, 45, -93, At(6)), "LongFast", At(6));

        svc.UpdateUser(User(Canonical(key), key, At(50), "Radio"), At(50)); // upgraded to 2.8: crc32(key)

        Assert.Equal([Canonical(key)], svc.GetUsers().Select(u => u.NodeNum));
        Assert.DoesNotContain(svc.GetNodes(), n => n.Id == OldNum);
        svc.UpdateUser(User(OldNum, key, At(7), "Radio"), At(7));
        svc.UpdateUser(User(OldNum, null, At(8), "Radio"), At(8));
        svc.UpdateLocalNodeList(Pos(OldNum, 45, -93, At(9)), "LongFast", At(9));
        svc.UpdateTelemetry(new NodeTelemetry(OldNum, 80, 4.1f, null, null, At(9)), At(9));
        Assert.Null(svc.GetUser(OldNum));
        Assert.Empty(svc.GetNodes());
        Assert.Null(svc.GetTelemetry(OldNum));
        Assert.Null(svc.GetPublicKey(OldNum));
        Assert.Equal(key, svc.GetSenderKey(OldNum)); // its DMs in history still decrypt
    }

    [Fact]
    public async Task Renumber_TheOldNumbersKey_IsSaved_SoItsDmsDecryptAfterAReload_ButNothingIsHiddenForGood()
    {
        var key = Key(7);
        var storage = new MemoryStorage();
        var a = New(storage, At(1000));
        a.UpdateUser(User(OldNum, key, At(5), "Radio"), At(5));
        a.UpdateUser(User(Canonical(key), key, At(50), "Radio"), At(50));
        await a.SaveNowAsync();

        // Chat is not saved: after a reload the old number's DMs come back from relay history, before any NODEINFO.
        var b = New(storage, At(2000));
        await b.LoadAsync();
        Assert.Equal(key, b.GetSenderKey(OldNum));
        Assert.Null(b.GetUser(OldNum));
        Assert.Null(b.GetPublicKey(OldNum)); // never a key to send with

        // Only the decryption key was saved, not the hiding: the number in use again with a key nobody holds is a node.
        var other = Key(8);
        b.UpdateUser(User(OldNum, other, At(60), "Reused"), At(60));
        Assert.Equal(other, b.GetSenderKey(OldNum));
        Assert.Equal("Reused", b.GetUser(OldNum)!.LongName);
    }

    [Fact]
    public void Renumber_NewestFirstReplay_OldNumbersPositionThenNodeInfo_LeavesOneNode()
    {
        var key = Key(7);
        var svc = New(now: At(1000));
        svc.UpdateUser(User(Canonical(key), key, At(50), "Radio"), At(50));
        svc.UpdateLocalNodeList(Pos(OldNum, 45, -93, At(9)), "LongFast", At(9)); // no key known for the old number yet
        svc.UpdateUser(User(OldNum, key, At(8), "Radio"), At(8));

        Assert.Equal([Canonical(key)], svc.GetUsers().Select(u => u.NodeNum));
        Assert.Empty(svc.GetNodes());
        svc.UpdateLocalNodeList(Pos(OldNum, 45, -93, At(7)), "LongFast", At(7));
        Assert.Empty(svc.GetNodes());
    }

    [Fact]
    public void Renumber_AnOldNumberWithAnotherKey_IsKept_AndTheNodeInfoIgnored()
    {
        var key = Key(7);
        var svc = New(now: At(1000));
        svc.UpdateUser(User(OldNum, Key(5), At(5), "Other"), At(5));
        svc.UpdateUser(User(Canonical(key), key, At(50), "Radio"), At(50));

        svc.UpdateUser(User(OldNum, key, At(60), "Spoof"), At(60));

        Assert.Equal("Other", svc.GetUser(OldNum)!.LongName);
        Assert.Equal(Key(5), svc.GetPublicKey(OldNum));
        Assert.False(svc.HasKeyMismatch(OldNum));
    }

    [Fact]
    public void Renumber_TheOldNumber_ComesBackWithAnUnheldKey_OrOnceTheNewNodeIsRemoved()
    {
        var key = Key(7);
        var svc = New(now: At(1000));
        svc.UpdateUser(User(OldNum, key, At(5), "Radio"), At(5));
        svc.UpdateUser(User(Canonical(key), key, At(50), "Radio"), At(50));

        svc.UpdateUser(User(OldNum, Key(9), At(60), "New owner"), At(60)); // a different device took the number
        Assert.Equal(Key(9), svc.GetPublicKey(OldNum));

        var other = New(now: At(1000));
        other.UpdateUser(User(OldNum, key, At(5), "Radio"), At(5));
        other.UpdateUser(User(Canonical(key), key, At(50), "Radio"), At(50));
        other.RemoveNode(Canonical(key)); // e.g. a forged new-number node: removing it undoes the hiding
        other.UpdateUser(User(OldNum, key, At(6), "Radio"), At(6));
        Assert.Equal("Radio", other.GetUser(OldNum)!.LongName);
    }

    [Fact]
    public void TwoOldNumbersWithTheSameKey_BothStay_WithoutTheNewNumber()
    {
        // Android: direction is ambiguous between non-canonical numbers, so neither replaces the other.
        var key = Key(7);
        var svc = New(now: At(1000));
        svc.UpdateUser(User(OldNum, key, At(5), "A"), At(5));
        svc.UpdateUser(User(OldNum + 1, key, At(6), "B"), At(6));
        Assert.Equal(2, svc.GetUsers().Count);
    }

    // ---- Key rule ----

    [Fact]
    public void Key_FirstSeenByRelayTimeWins_InEveryArrivalOrder()
    {
        foreach (var order in new[] { new[] { 0, 1 }, new[] { 1, 0 } })
        {
            var s = New();
            var seen = new[] { (Key(1), At(10)), (Key(2), At(20)) };
            foreach (var i in order) s.UpdateUser(User(5, seen[i].Item1, seen[i].Item2, "N"), seen[i].Item2);

            Assert.Equal(Key(1), s.GetPublicKey(5));
            Assert.True(s.HasKeyMismatch(5));
            Assert.Equal(Key(2), s.GetOfferedKey(5));
        }
    }

    [Fact]
    public void Key_SameKey_NoMismatch_AndEarliestTimeKept()
    {
        var s = New();
        s.UpdateUser(User(5, Key(1), At(30), "N"), At(30));
        s.UpdateUser(User(5, Key(1), At(10), "N"), At(10));
        s.UpdateUser(User(5, Key(1), At(50), "N"), At(50));
        Assert.False(s.HasKeyMismatch(5));
        Assert.Null(s.GetOfferedKey(5));
        // The earlier time sticks: a different key at 20 is later than... 10, so it is only offered.
        s.UpdateUser(User(5, Key(2), At(20), "N"), At(20));
        Assert.Equal(Key(1), s.GetPublicKey(5));
        Assert.True(s.HasKeyMismatch(5));
    }

    [Fact]
    public void Key_LaterDifferentKey_IsOffered_AndLatestOfferedWins()
    {
        var s = New();
        s.UpdateUser(User(5, Key(1), At(10), "N"), At(10));
        s.UpdateUser(User(5, Key(2), At(20), "N"), At(20));
        s.UpdateUser(User(5, Key(3), At(30), "N"), At(30));
        s.UpdateUser(User(5, Key(4), At(25), "N"), At(25)); // older than the offered one: not kept
        Assert.Equal(Key(1), s.GetPublicKey(5));
        Assert.Equal(Key(3), s.GetOfferedKey(5));
    }

    [Fact]
    public void Key_EarlierDifferentKey_SwapsAndPreviousBecomesOffered()
    {
        var s = New();
        s.UpdateUser(User(5, Key(2), At(20), "N"), At(20));
        s.UpdateUser(User(5, Key(1), At(10), "N"), At(10));
        Assert.Equal(Key(1), s.GetPublicKey(5));
        Assert.Equal(Key(1), s.GetUser(5)!.PublicKey);
        Assert.Equal(Key(2), s.GetOfferedKey(5));
        Assert.True(s.HasKeyMismatch(5));
    }

    [Fact]
    public void Key_NodeInfoWithoutKey_KeepsRecordedKey()
    {
        var s = New();
        s.UpdateUser(User(5, Key(1), At(10), "N"), At(10));
        s.UpdateUser(User(5, null, At(20), "N2"), At(20));
        Assert.Equal(Key(1), s.GetPublicKey(5));
        Assert.Equal("N2", s.GetUser(5)!.LongName);
    }

    [Fact]
    public void Key_MissingRelayTime_UsesRelayNow()
    {
        var clock = At(100);
        var s = new NodeService(NullLogger<NodeService>.Instance) { RelayNow = () => clock };
        s.UpdateUser(User(5, Key(1), At(1), "N"));
        clock = At(200);
        s.UpdateUser(User(5, Key(2), At(2), "N"));
        Assert.Equal(Key(1), s.GetPublicKey(5));
        Assert.True(s.HasKeyMismatch(5));
    }

    // ---- Removal floor ----

    [Fact]
    public void Remove_ClearsData_IgnoresHistoryUpToTheFloor_AcceptsNewer()
    {
        var s = New(now: At(100));
        s.UpdateUser(User(5, Key(1), At(10), "Eve"), At(10));
        s.UpdateLocalNodeList(Pos(5, 40, -90, At(11)), "LongFast", At(11));
        s.UpdateWaypoint(new MeshWaypoint(9, 5, 40, -90, "W", "", 0x1F4CD, null, At(12)), At(100), At(12));
        s.UpdateTelemetry(new NodeTelemetry(5, 50, null, null, null, At(13)), At(13));

        s.RemoveNode(5);

        Assert.Null(s.GetUser(5));
        Assert.Null(s.GetPublicKey(5));
        Assert.Empty(s.GetNodes());
        Assert.Empty(s.GetNodesOnChannels(["LongFast"]).Select(p => p.Node));
        Assert.Null(s.GetWaypoint(9));
        Assert.Null(s.GetTelemetry(5));

        // History the relay saw before (and exactly at) the removal comes back and is ignored.
        s.UpdateUser(User(5, Key(1), At(10), "Eve"), At(10));
        s.UpdateUser(User(5, Key(1), At(100), "Eve"), At(100));
        s.UpdateLocalNodeList(Pos(5, 40, -90, At(50)), "LongFast", At(50));
        s.UpdateWaypoint(new MeshWaypoint(9, 5, 40, -90, "W", "", 0x1F4CD, null, At(50)), At(100), At(50));
        Assert.Null(s.GetUser(5));
        Assert.Empty(s.GetNodes());
        Assert.Null(s.GetWaypoint(9));

        // Later: back, with whatever key it now announces as the first key of the new life.
        s.UpdateUser(User(5, Key(7), At(150), "Eve"), At(150));
        Assert.Equal(Key(7), s.GetPublicKey(5));
        Assert.False(s.HasKeyMismatch(5));
    }

    [Fact]
    public async Task Remove_NeverTouchesChat_AndPersistsImmediately()
    {
        var storage = new MemoryStorage();
        var s = New(storage, At(100));
        s.UpdateUser(User(5, Key(1), At(10), "Eve"), At(10));
        s.RemoveNode(5);
        await s.SaveNowAsync();
        Assert.Contains("removedAtMs", storage.Items["node_db"]);
    }

    // ---- Clean / reset ----

    [Fact]
    public void Clean_RemovesNodesOlderThanDays_MinSevenDays_KeepsOwn()
    {
        var now = At(0).AddDays(100);
        var s = New(now: now);
        s.UpdateUser(User(1, null, now.AddDays(-40), "Old"), now.AddDays(-40));
        s.UpdateUser(User(2, null, now.AddDays(-10), "Mid"), now.AddDays(-10));
        s.UpdateUser(User(3, null, now.AddDays(-2), "New"), now.AddDays(-2));
        s.UpdateUser(User(4, null, now.AddDays(-40), "Me"), now.AddDays(-40));

        Assert.Equal(new uint[] { 1, 2 }, s.FindCleanable(1, false, keep: 4)); // 1 day is raised to 7
        Assert.Equal(new uint[] { 1 }, s.FindCleanable(30, false, keep: 4));
        Assert.Equal(1, s.CleanNodes(30, false, keep: 4));
        Assert.Null(s.GetUser(1));
        Assert.NotNull(s.GetUser(2));
        Assert.NotNull(s.GetUser(4));
    }

    [Fact]
    public void Clean_OnlyUnknown_SkipsNamedNodes()
    {
        var now = At(0).AddDays(100);
        var s = New(now: now);
        s.UpdateUser(User(1, null, now.AddDays(-40), "Named"), now.AddDays(-40));
        s.UpdateUser(User(2, null, now.AddDays(-40), ""), now.AddDays(-40));
        s.UpdateLocalNodeList(Pos(3, 40, -90, now.AddDays(-40)), null, now.AddDays(-40)); // positioned, never named

        Assert.Equal(new uint[] { 2, 3 }, s.FindCleanable(7, onlyUnknown: true));
        Assert.Equal(new uint[] { 1, 2, 3 }, s.FindCleanable(7, onlyUnknown: false));

        // Someone the user talks with keeps their record, and with it the key the conversation is pinned to.
        s.Contacts = () => [2];
        Assert.Equal(new uint[] { 1, 3 }, s.FindCleanable(7, onlyUnknown: false));
        s.Contacts = () => null; // not known yet: nothing is offered for cleaning
        Assert.Empty(s.FindCleanable(7, onlyUnknown: false));
    }

    [Fact]
    public void Reset_RemovesEveryNodeExceptOwn_WithFloors()
    {
        var s = New(now: At(100));
        s.UpdateUser(User(1, Key(1), At(1), "A"), At(1));
        s.UpdateUser(User(2, Key(2), At(2), "B"), At(2));
        s.UpdateLocalNodeList(Pos(3, 40, -90, At(3)), "LongFast", At(3));
        s.UpdateUser(User(9, Key(9), At(4), "Me"), At(4));

        Assert.Equal(3, s.ResetNodes(keep: 9));
        Assert.Empty(s.GetNodes());
        Assert.Equal(new[] { 9u }, s.GetUsers().Select(u => u.NodeNum));
        s.UpdateUser(User(1, Key(1), At(50), "A"), At(50));
        Assert.Null(s.GetUser(1));
        s.UpdateUser(User(1, Key(1), At(150), "A"), At(150));
        Assert.NotNull(s.GetUser(1));
    }

    // ---- Router: relay time, request user info ----

    private sealed class RouterRig
    {
        public readonly Mock<IMqttService> Mqtt = new();
        public readonly Mock<IStorageInterop> Storage = new();
        public readonly NodeService Nodes = new(NullLogger<NodeService>.Instance);
        public readonly MeshIdentityService Identity;
        public readonly ChannelService Channels;
        public readonly MessageRouterService Router;
        public readonly List<(string Topic, byte[] Payload)> Sent = new();
        public readonly MeshChannel Chan = MeshChannel.FromBase64("LongFast", "AQ==");

        public RouterRig()
        {
            Mqtt.SetupGet(m => m.Region).Returns("US");
            Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .Callback<string, byte[], IReadOnlyDictionary<string, string>, CancellationToken>((t, p, _, _) => Sent.Add((t, p))).Returns(Task.CompletedTask);
            Identity = new MeshIdentityService(Storage.Object, NullLogger<MeshIdentityService>.Instance);
            Channels = TestChannels.WithLongFast(Storage.Object);
            Router = new MessageRouterService(Mqtt.Object, Nodes, Identity, Channels, NullLogger<MessageRouterService>.Instance, new OutboundQueue(Mqtt.Object, interval: TimeSpan.Zero))
            { InboundSlice = TimeSpan.MaxValue };
        }

        public void Raise(MeshPublish p, DateTime relay) => Mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(p.Topic, p.Payload, relay, false));
    }

    [Fact]
    public async Task RequestUserInfo_SendsOurNodeInfoDirectlyWithWantResponse()
    {
        var rig = new RouterRig();
        rig.Mqtt.SetupGet(m => m.IsConnected).Returns(true);
        await rig.Router.StartAsync();
        rig.Nodes.NoteHeardOn(0x4242, "LongFast", DateTime.UtcNow); // requests go on the node's recorded channel
        rig.Sent.Clear();

        await rig.Router.RequestUserInfoAsync(0x4242);

        var (topic, payload) = Assert.Single(rig.Sent);
        Assert.StartsWith("msh/US/2/e/LongFast/", topic);
        var d = MeshPacketCodec.TryDecode(payload, rig.Channels.Channels)!;
        Assert.Equal(0x4242u, d.Packet.To);
        Assert.Equal(rig.Identity.Current!.NodeNum, d.Packet.From);
        Assert.Equal(PortNum.NodeinfoApp, d.Data!.Portnum);
        Assert.True(d.Data.WantResponse);
        Assert.Equal(rig.Identity.Current.PublicKey, Meshtastic.Protobufs.User.Parser.ParseFrom(d.Data.Payload).PublicKey.ToByteArray());

        await Assert.ThrowsAsync<ArgumentException>(() => rig.Router.RequestUserInfoAsync(rig.Identity.Current.NodeNum));
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Router.RequestUserInfoAsync(MeshPacketCodec.BroadcastAddress));
    }

    [Fact]
    public async Task Router_PassesRelayTime_SoEarlierKeyWinsWhateverTheArrivalOrder()
    {
        var rig = new RouterRig();
        await rig.Router.StartAsync();
        var other = MeshPacketCodecTests.NewIdentity();
        var (_, laterKey) = MeshCrypto.GenerateKeyPair();
        var spoof = MeshPacketCodecTests.ForgedChannelPacket("US", other.NodeNum, rig.Chan, MeshPacketCodecTests.NodeInfoFor(other.NodeNum, laterKey));

        // The spoofed announcement arrives first but the relay saw the real one earlier.
        rig.Raise(spoof, At(20));
        rig.Raise(MeshPacketCodec.BuildChannelPacket("US", other, rig.Chan, MeshPacketCodec.NodeInfoData(other)), At(10));

        Assert.Equal(other.PublicKey, rig.Nodes.GetPublicKey(other.NodeNum));
        Assert.Equal(laterKey, rig.Nodes.GetOfferedKey(other.NodeNum));
        Assert.True(rig.Nodes.HasKeyMismatch(other.NodeNum));
    }

    [Fact]
    public async Task Router_IgnoresPacketsAtOrBeforeRemoval_ButKeepsChat()
    {
        var rig = new RouterRig();
        await rig.Router.StartAsync();
        var other = MeshPacketCodecTests.NewIdentity();
        rig.Nodes.RelayNow = () => At(100);

        rig.Raise(MeshPacketCodec.BuildChannelPacket("US", other, rig.Chan, MeshPacketCodec.NodeInfoData(other)), At(10));
        rig.Raise(MeshPacketCodec.BuildChannelPacket("US", other, rig.Chan, MeshPacketCodec.TextData("hello")), At(11));
        rig.Nodes.RemoveNode(other.NodeNum);
        rig.Raise(MeshPacketCodec.BuildChannelPacket("US", other, rig.Chan, MeshPacketCodec.NodeInfoData(other)), At(90)); // replayed history

        Assert.Null(rig.Nodes.GetUser(other.NodeNum));
        Assert.Single(rig.Router.Messages);

        rig.Raise(MeshPacketCodec.BuildChannelPacket("US", other, rig.Chan, MeshPacketCodec.NodeInfoData(other)), At(150));
        Assert.Equal(other.PublicKey, rig.Nodes.GetPublicKey(other.NodeNum));
    }

    // ---- Private key import ----

    [Fact]
    public async Task ImportPrivateKey_DerivesPublicKeyAndNodeNumber_RaisesIdentityChanged()
    {
        var storage = new MemoryStorage();
        var identity = new MeshIdentityService(storage, NullLogger<MeshIdentityService>.Instance);
        var before = await identity.GetAsync();
        var (priv, pub) = MeshCrypto.GenerateKeyPair();
        var raised = 0;
        identity.OnIdentityChanged += () => raised++;

        var after = await identity.ImportPrivateKeyAsync("  " + Convert.ToBase64String(priv) + " ");

        Assert.Equal(RelayMessenger.Shared.MeshNodeNumber.FromPublicKey(pub), after.NodeNum); // the node follows the key (firmware 2.8)
        Assert.Equal(before.LongName, after.LongName);
        Assert.Equal(priv, after.PrivateKey);
        Assert.Equal(pub, after.PublicKey);
        Assert.Equal(1, raised);
        Assert.Same(after, identity.Current);

        var reloaded = new MeshIdentityService(storage, NullLogger<MeshIdentityService>.Instance);
        Assert.Equal(pub, (await reloaded.GetAsync()).PublicKey);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64!!")]
    [InlineData("AAAA")]
    public async Task ImportPrivateKey_Invalid_ThrowsAndChangesNothing(string text)
    {
        var identity = new MeshIdentityService(new MemoryStorage(), NullLogger<MeshIdentityService>.Instance);
        var before = await identity.GetAsync();
        var raised = 0;
        identity.OnIdentityChanged += () => raised++;

        await Assert.ThrowsAsync<ArgumentException>(() => identity.ImportPrivateKeyAsync(text));
        await Assert.ThrowsAsync<ArgumentException>(() => identity.ImportPrivateKeyAsync(Convert.ToBase64String(new byte[32])));

        Assert.Same(before, identity.Current);
        Assert.Equal(0, raised);
    }
}
