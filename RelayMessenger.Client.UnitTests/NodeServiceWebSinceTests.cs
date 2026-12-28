using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>"Seen on the web app" and contacts on the node record (docs/direct-delivery-plan.md, Client, State).</summary>
public class NodeServiceWebSinceTests
{
    private sealed class MemoryStorage : IStorageInterop
    {
        public readonly Dictionary<string, string> Items = new();
        public Task<string?> GetItemAsync(string key) => Task.FromResult(Items.TryGetValue(key, out var v) ? v : null);
        public Task SetItemAsync(string key, string value) { Items[key] = value; return Task.CompletedTask; }
    }

    private static readonly DateTime T0 = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static byte[] NewKey() => MeshCrypto.GenerateKeyPair().PublicKey;
    private static uint NodeOf(byte[] key) => MeshNodeNumber.FromPublicKey(key);
    private static NodeService New(MemoryStorage? storage = null) => new(NullLogger<NodeService>.Instance, storage, storage is null ? null : new JsonRows(storage));
    private static MeshUser User(uint n, byte[]? key, string name = "") => new(n, name, name.Length > 0 ? name[..Math.Min(4, name.Length)] : "", key, "", T0, "");

    private static (NodeService Nodes, uint Node, byte[] Key) WithKey(MemoryStorage? storage = null, long keyAtMs = 1000)
    {
        var nodes = New(storage);
        var key = NewKey();
        nodes.UpdateUser(User(NodeOf(key), key), DateTime.UnixEpoch.AddMilliseconds(keyAtMs));
        return (nodes, NodeOf(key), key);
    }

    [Fact]
    public void NobodyIsSeenOnTheWebApp_UntilSomethingShowsIt()
        => Assert.Null(WithKey().Nodes.GetWebSinceMs(1234));

    [Fact]
    public void ALiveWebProvenPacket_WithTheKeyOnRecord_MarksThemSeen_AndSaysItWasTheFirstTime()
    {
        var (nodes, node, key) = WithKey();
        Assert.True(nodes.NoteLiveWebProven(node, key, 5000));
        Assert.Equal(5000, nodes.GetWebSinceMs(node));
        Assert.False(nodes.NoteLiveWebProven(node, key, 6000));
    }

    [Fact]
    public void APacketWithAnotherKey_DoesNotCount()
    {
        var (nodes, node, _) = WithKey();
        Assert.False(nodes.NoteLiveWebProven(node, NewKey(), 5000));
        Assert.False(nodes.NoteSeenOnWeb(node, NewKey(), 5000));
        Assert.Null(nodes.GetWebSinceMs(node));
    }

    [Fact]
    public void ANodeWithoutAKey_CannotBeSeenOnTheWebApp()
        => Assert.False(New().NoteSeenOnWeb(77, NewKey(), 5000));

    [Fact]
    public void TheEarliestTimeWins_WhateverTheOrder()
    {
        var (nodes, node, key) = WithKey();
        nodes.NoteSeenOnWeb(node, key, 9000);
        Assert.False(nodes.NoteSeenOnWeb(node, key, 4000));
        Assert.False(nodes.NoteSeenOnWeb(node, key, 8000));
        Assert.Equal(4000, nodes.GetWebSinceMs(node));
    }

    [Fact]
    public void AppearingRaisesNodesUpdated_ButOnlyOnce()
    {
        var (nodes, node, key) = WithKey();
        var raised = 0;
        nodes.OnNodesUpdated += () => raised++;
        nodes.NoteSeenOnWeb(node, key, 5000);
        nodes.NoteSeenOnWeb(node, key, 6000);
        Assert.Equal(1, raised);
    }

    [Fact]
    public void WhatTheirWebAppSent_IsWhenTheyWereLastHeard_AndAContactLinkIsNot()
    {
        var nodes = New();
        var key = NewKey();
        var node = NodeOf(key);
        nodes.RecordContact(node, key, "Ann", "Ann", 1000);
        nodes.NoteSeenOnWeb(node, key, 5000); // a contact link the user opened: Ann did nothing
        Assert.Null(nodes.GetLastHeard(node));

        nodes.NoteHeardOnWeb(node, NewKey(), 7000); // not the key on record
        Assert.Null(nodes.GetLastHeard(node));

        nodes.NoteHeardOnWeb(node, key, 9000);
        nodes.NoteHeardOnWeb(node, key, 8000); // history brings the older one later
        Assert.Equal(DateTime.UnixEpoch.AddMilliseconds(9000), nodes.GetLastHeard(node));
        Assert.Equal(5000, nodes.GetWebSinceMs(node));
    }

    [Fact]
    public void HearingThemAgain_RaisesNodesUpdated_OnceAMinuteAtMost()
    {
        var (nodes, node, key) = WithKey();
        var start = new DateTimeOffset(T0).ToUnixTimeMilliseconds();
        nodes.NoteHeardOnWeb(node, key, start);
        var raised = 0;
        nodes.OnNodesUpdated += () => raised++;
        nodes.NoteHeardOnWeb(node, key, start + 10_000);
        Assert.Equal(0, raised);
        nodes.NoteHeardOnWeb(node, key, start + 90_000);
        Assert.Equal(1, raised);
    }

    /// <summary>A fast chat: no two texts are a minute apart, and the time they were last heard is saved all the same.</summary>
    [Fact]
    public async Task HearingThemEvery40Seconds_IsSaved_ToAMinute()
    {
        var storage = new MemoryStorage();
        var (nodes, node, key) = WithKey(storage);
        var start = new DateTimeOffset(T0).ToUnixTimeMilliseconds();
        nodes.NoteHeardOnWeb(node, key, start);
        await nodes.FlushAsync();

        var last = start;
        for (var i = 0; i < 60; i++) nodes.NoteHeardOnWeb(node, key, last += 40_000);
        await nodes.FlushAsync(); // the app is closed

        var again = New(storage);
        await again.LoadAsync();
        Assert.InRange(DateTime.UnixEpoch.AddMilliseconds(last) - again.GetLastHeard(node)!.Value, TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void AChangeOfTheKeyOnRecord_ClearsWhenTheyWereSeen()
    {
        var (nodes, node, key) = WithKey(keyAtMs: 5000);
        nodes.NoteSeenOnWeb(node, key, 6000);

        var earlier = NewKey(); // seen earlier by the relay than the one held: it becomes the key
        nodes.UpdateUser(User(node, earlier), DateTime.UnixEpoch.AddMilliseconds(100));

        Assert.Equal(earlier, nodes.GetPublicKey(node));
        Assert.Null(nodes.GetWebSinceMs(node));
    }

    [Fact]
    public void AMismatchingKeyOffered_DoesNotClearWhenTheyWereSeen()
    {
        var (nodes, node, key) = WithKey(keyAtMs: 1000);
        nodes.NoteSeenOnWeb(node, key, 6000);
        nodes.UpdateUser(User(node, NewKey()), DateTime.UnixEpoch.AddMilliseconds(9000));
        Assert.Equal(6000, nodes.GetWebSinceMs(node));
    }

    [Fact]
    public void RemovingTheNode_ClearsWhenTheyWereSeen_AndRaisesNodesUpdated()
    {
        var (nodes, node, key) = WithKey();
        nodes.NoteSeenOnWeb(node, key, 6000);
        var raised = 0;
        nodes.OnNodesUpdated += () => raised++;
        nodes.RemoveNode(node);
        Assert.Null(nodes.GetWebSinceMs(node));
        Assert.True(raised > 0);
        Assert.False(nodes.NoteSeenOnWeb(node, key, 7000)); // its key went too
    }

    [Fact]
    public async Task WhenTheyWereSeen_IsSavedWithTheNode()
    {
        var storage = new MemoryStorage();
        var (nodes, node, key) = WithKey(storage);
        nodes.NoteSeenOnWeb(node, key, 6000);
        await nodes.SaveNowAsync();

        var reloaded = New(storage);
        await reloaded.LoadAsync();
        Assert.Equal(6000, reloaded.GetWebSinceMs(node));
    }

    [Fact]
    public async Task ASavedTime_IsNotTakenForAnotherKeyHeldNow()
    {
        var storage = new MemoryStorage();
        var (nodes, node, key) = WithKey(storage);
        nodes.NoteSeenOnWeb(node, key, 6000);
        await nodes.SaveNowAsync();

        var reloaded = New(storage);
        reloaded.UpdateUser(User(node, NewKey()), DateTime.UnixEpoch.AddMilliseconds(10)); // live data first, another key
        await reloaded.LoadAsync();
        Assert.Null(reloaded.GetWebSinceMs(node));
    }

    // ---- Contacts ----

    [Fact]
    public void ARecordedContact_GivesAKeyAndNames_WhereNoneAreOnRecord()
    {
        var nodes = New();
        var key = NewKey();
        Assert.True(nodes.RecordContact(NodeOf(key), key, "Ada Lovelace", "ADA", 5000));
        Assert.Equal(key, nodes.GetPublicKey(NodeOf(key)));
        Assert.Equal("Ada Lovelace", nodes.GetUser(NodeOf(key))!.LongName);
    }

    [Fact]
    public void AContactsNames_AreCutToTheAppsLimits()
    {
        var nodes = New();
        var key = NewKey();
        nodes.RecordContact(NodeOf(key), key, new string('x', 80), "ABCDEFG", 5000);
        var user = nodes.GetUser(NodeOf(key))!;
        Assert.Equal(MeshIdentityService.MaxLongNameBytes, user.LongName.Length);
        Assert.Equal(MeshIdentityService.MaxShortNameBytes, user.ShortName.Length);
    }

    [Fact]
    public void AContact_DoesNotReplaceNamesOnRecord_ButANodeInfoReplacesThem()
    {
        var nodes = New();
        var key = NewKey();
        var node = NodeOf(key);
        nodes.UpdateUser(User(node, key, "Real name"), DateTime.UnixEpoch.AddMilliseconds(100));
        nodes.RecordContact(node, key, "From a link", "LNK", 5000);
        Assert.Equal("Real name", nodes.GetUser(node)!.LongName);

        var other = NewKey();
        var n2 = NodeOf(other);
        nodes.RecordContact(n2, other, "From a link", "LNK", 5000);
        nodes.UpdateUser(User(n2, other, "Own name"), DateTime.UnixEpoch.AddMilliseconds(100)); // even one the relay saw long ago
        Assert.Equal("Own name", nodes.GetUser(n2)!.LongName);
    }

    [Fact]
    public void AContactWithAKeyThatDiffers_IsOffered_NotRecorded_AndReturnsFalse()
    {
        var (nodes, node, key) = WithKey();
        var other = NewKey();
        Assert.False(nodes.RecordContact(node, other, "X", "X", 9_000_000));
        Assert.Equal(key, nodes.GetPublicKey(node));
        Assert.True(nodes.HasKeyMismatch(node));
        Assert.Equal(other, nodes.GetOfferedKey(node));
    }

    [Fact]
    public void ADirectMessageWithADifferentKey_IsNotedAsOffered_ButOnlyAgainstAKeyOnRecord()
    {
        var (nodes, node, key) = WithKey();
        Assert.False(nodes.NoteOfferedKey(node, key, 5000));
        Assert.True(nodes.NoteOfferedKey(node, NewKey(), 5000));
        Assert.True(nodes.HasKeyMismatch(node));
        Assert.False(New().NoteOfferedKey(5, NewKey(), 5000));
    }

    [Fact]
    public void AContactThatIsNotAUsableKey_IsRefused()
    {
        var nodes = New();
        Assert.False(nodes.RecordContact(1234, new byte[31], "A", "A", 1));
    }

    [Fact]
    public async Task AContact_GivesTheKeyToDecryptWith_ForANodeOnRecordWithNamesButNoKey_AndKeepsItsNames()
    {
        var storage = new MemoryStorage();
        var nodes = New(storage);
        var key = NewKey();
        var node = NodeOf(key);
        nodes.UpdateUser(User(node, null, "Real name"), DateTime.UnixEpoch.AddMilliseconds(100));
        Assert.Null(nodes.GetPublicKey(node));

        Assert.True(nodes.RecordContact(node, key, "From a link", "LNK", 5000));
        Assert.Equal(key, nodes.GetPublicKey(node));
        Assert.Equal(key, nodes.GetSenderKey(node));
        Assert.Equal("Real name", nodes.GetUser(node)!.LongName);

        await nodes.SaveNowAsync();
        var reloaded = New(storage);
        await reloaded.LoadAsync();
        Assert.Equal(key, reloaded.GetPublicKey(node));
        Assert.Equal("Real name", reloaded.GetUser(node)!.LongName);
    }

    [Fact]
    public async Task AContactWithNoNames_StillGivesTheKeyToDecryptWith_AlsoAfterAReload()
    {
        var storage = new MemoryStorage();
        var nodes = New(storage);
        var key = NewKey();
        var node = NodeOf(key);

        Assert.True(nodes.RecordContact(node, key, null, null, 5000));
        Assert.Equal(key, nodes.GetPublicKey(node));
        Assert.Equal(key, nodes.GetSenderKey(node));

        await nodes.SaveNowAsync();
        var reloaded = New(storage);
        await reloaded.LoadAsync();
        Assert.Equal(key, reloaded.GetPublicKey(node));
    }

    // ---- Names that came sealed on web/ (docs/conversation-modes-plan.md §5.6) ----

    [Fact]
    public async Task ANewerSealedName_ReplacesAnOlderOne_InAnyOrder_AlsoAfterAReload()
    {
        var storage = new MemoryStorage();
        var nodes = New(storage);
        var key = NewKey();
        Assert.True(nodes.RecordMember(NodeOf(key), key, "Second", "2ND", 2000));
        nodes.NoteSealedNames(NodeOf(key), key, "First", "1ST", 1000); // history brings older ones last
        Assert.Equal(("Second", "2ND"), (nodes.GetUser(NodeOf(key))!.LongName, nodes.GetUser(NodeOf(key))!.ShortName));
        nodes.NoteSealedNames(NodeOf(key), key, "", "", 2500); // no names say nothing
        nodes.NoteSealedNames(NodeOf(key), NewKey(), "Impostor", "IMP", 2600);
        await nodes.SaveNowAsync();

        var again = New(storage);
        await again.LoadAsync();
        again.NoteSealedNames(NodeOf(key), key, "First", "1ST", 1000);
        Assert.Equal("Second", again.GetUser(NodeOf(key))!.LongName);
        again.NoteSealedNames(NodeOf(key), key, "Third", "3RD", 3000);
        Assert.Equal(("Third", "3RD"), (again.GetUser(NodeOf(key))!.LongName, again.GetUser(NodeOf(key))!.ShortName));
    }

    [Fact]
    public void ANodeInfo_WinsOverEverySealedName_WhicheverCameFirst()
    {
        var (nodes, node, key) = (New(), 0u, NewKey());
        node = NodeOf(key);
        nodes.RecordMember(node, key, "Sealed", "SEAL", 9_000_000_000_000);
        nodes.UpdateUser(User(node, key, "Announced"), T0);
        Assert.Equal("Announced", nodes.GetUser(node)!.LongName);
        nodes.NoteSealedNames(node, key, "Sealed later", "LATE", 9_900_000_000_000);
        Assert.Equal("Announced", nodes.GetUser(node)!.LongName);
    }

    [Fact]
    public void AContactLinksNames_GiveWayToASealedName_ButNeverReplaceOne()
    {
        var (nodes, key) = (New(), NewKey());
        nodes.RecordContact(NodeOf(key), key, "From the link", "LINK", 5000);
        nodes.NoteSealedNames(NodeOf(key), key, "Their own", "OWN", 1000);
        Assert.Equal("Their own", nodes.GetUser(NodeOf(key))!.LongName);
        nodes.RecordContact(NodeOf(key), key, "From the link", "LINK", 6000);
        Assert.Equal("Their own", nodes.GetUser(NodeOf(key))!.LongName);
    }

    [Fact]
    public void AMember_IsRecordedAndSeen_AnotherKeyIsNot_AndARemovedNodeStaysRemoved()
    {
        var (nodes, key) = (New(), NewKey());
        var node = NodeOf(key);
        Assert.True(nodes.RecordMember(node, key, "Ann", "ANN", 5000));
        Assert.Equal(key, nodes.GetPublicKey(node));
        Assert.Equal(5000, nodes.GetWebSinceMs(node));

        Assert.False(nodes.RecordMember(node, NewKey(), "Someone else", "ELSE", 6000));
        Assert.True(nodes.HasKeyMismatch(node));
        Assert.Equal("Ann", nodes.GetUser(node)!.LongName);

        nodes.RelayNow = () => DateTime.UnixEpoch.AddMilliseconds(10_000);
        nodes.RemoveNode(node);
        Assert.True(nodes.RecordMember(node, key, "Ann", "ANN", 7000)); // stored from before the removal: shown, not recorded
        Assert.Null(nodes.GetUser(node));
        Assert.True(nodes.RecordMember(node, key, "Ann", "ANN", 11_000)); // written since
        Assert.Equal("Ann", nodes.GetUser(node)!.LongName);
    }
}
