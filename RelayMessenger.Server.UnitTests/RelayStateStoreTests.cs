using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Shared;
using Xunit;
using RelayMessenger.Server.Access;

namespace RelayMessenger.Server.UnitTests;

public sealed class RelayStateStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "relay-state-" + Guid.NewGuid().ToString("N"));
    private string File_ => Path.Combine(_dir, "leases.json");

    public RelayStateStoreTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 3, 18, 0, 0, TimeSpan.Zero);

    private RelayStateStore Create() => new(File_, NullLogger<RelayStateStore>.Instance, new FixedTime(Now));

    [Fact]
    public void MissingFile_IsEmpty()
    {
        var s = Create();
        Assert.Empty(s.Kept);
        Assert.False(File.Exists(File_));
    }

    [Fact]
    public void AddKept_RoundTripsThroughTheFile()
    {
        var ch = ConversationId.Channel("LongFast", 8);
        var s = Create();
        Assert.True(s.AddKept(ch, "!0a0b0c0d"));
        Assert.False(s.AddKept(ch, "!other"));
        Assert.True(s.IsKept(ch));

        var again = Create();
        var k = Assert.Single(again.Kept);
        Assert.Equal(ch, k.Conversation);
        Assert.Equal("!0a0b0c0d", k.By);
        Assert.Equal(Now.UtcDateTime, k.AtUtc);

        var json = JsonNode.Parse(File.ReadAllText(File_))!;
        Assert.Equal("LongFast", (string?)json["kept"]![0]!["channel"]);
        Assert.Equal(8, (int?)json["kept"]![0]!["hash"]);
        Assert.Equal("2026-12-03T18:00:00Z", (string?)json["kept"]![0]!["at"]);
    }

    [Fact]
    public void AddKept_RejectsDirectConversations()
    {
        Assert.False(Create().AddKept(ConversationId.Direct(1, 2), "!x"));
    }

    [Fact]
    public void RemoveKept_RemovesAndPersists()
    {
        var ch = ConversationId.Channel("A", 1);
        var s = Create();
        s.AddKept(ch, "!x");
        Assert.True(s.RemoveKept(ch));
        Assert.False(s.RemoveKept(ch));
        Assert.Empty(Create().Kept);
    }

    [Fact]
    public void CorruptFile_IsMovedToBadAndStartsEmpty()
    {
        File.WriteAllText(File_, "{ not json");
        File.WriteAllText(File_ + ".bad", "older");
        var s = Create();
        Assert.Empty(s.Kept);
        Assert.False(File.Exists(File_));
        Assert.Equal("{ not json", File.ReadAllText(File_ + ".bad"));
        Assert.True(s.AddKept(ConversationId.Channel("A", 1), "!x")); // usable afterwards
    }

    [Fact]
    public void InvalidEntries_AreSkipped()
    {
        File.WriteAllText(File_, """
            { "kept": [ { "channel": "", "hash": 1, "by": "!a", "at": "2026-12-03T18:00:00Z" },
                        { "channel": "Ok", "hash": 300, "by": "!a", "at": "2026-12-03T18:00:00Z" },
                        { "channel": "Ok", "hash": 5, "by": "!a", "at": "nope" },
                        7,
                        { "channel": "Good", "hash": 5, "by": "!a", "at": "2026-12-03T18:00:00Z" } ] }
            """);
        var s = Create();
        Assert.Equal(ConversationId.Channel("Good", 5), Assert.Single(s.Kept).Conversation);
    }

    [Fact]
    public void ApprovedAndLeases_RoundTripThroughTheFile()
    {
        var key = KeyText.Of(new byte[32].Select((_, i) => (byte)(i + 1)).ToArray());
        var hiking = ConversationId.Channel("Hiking", 61);
        var dm = ConversationId.Direct(0xa1b2c3d4, 0x11223344);
        var s = Create();
        Assert.True(s.AddApproved(key, "Alice", "!0a0b0c0d"));
        Assert.False(s.AddApproved(key, "Alice", "!0a0b0c0d"));
        Assert.True(s.AddLease(hiking, key));
        Assert.True(s.AddLease(dm, key));
        Assert.False(s.AddLease(dm, key));

        var json = JsonNode.Parse(File.ReadAllText(File_))!;
        Assert.Equal("Alice", (string?)json["approved"]![0]!["label"]);
        Assert.Equal(key, (string?)json["approved"]![0]!["key"]);
        Assert.Equal("Hiking", (string?)json["leases"]![0]!["channel"]);
        Assert.Equal(61, (int?)json["leases"]![0]!["hash"]);
        Assert.Equal("!11223344", (string?)json["leases"]![1]!["dm"]![0]);
        Assert.Equal("!a1b2c3d4", (string?)json["leases"]![1]!["dm"]![1]);
        Assert.Equal(key, (string?)json["leases"]![1]!["ownerKey"]);
        // No node is stored next to a key: it is always derived from the key (crc32, firmware 2.8).
        Assert.Null(json["approved"]![0]!["node"]);
        Assert.Null(json["leases"]![1]!["owner"]);
        var keyNode = KeyText.Node(MeshNodeNumber.FromPublicKey(Convert.FromBase64String(key)));

        var again = Create();
        Assert.True(again.IsApproved(key));
        Assert.Equal(keyNode, Assert.Single(again.Approved).Node);
        Assert.All(again.Leases, l => Assert.Equal(keyNode, l.Owner));
        Assert.Equal(2, again.LeaseCount(key));
        Assert.True(again.HasLease(dm, key));
        Assert.True(again.IsStored(hiking));
        Assert.Equal(dm, Assert.Single(again.LeasedDirects(0x11223344)));
        Assert.Equal(2, again.RemoveLeasesOf(key).Count);
        Assert.False(Create().IsStored(hiking));
        Assert.True(again.RemoveApproved(key));
        Assert.False(Create().IsApproved(key));
    }

    [Fact]
    public void InvalidApprovedAndLeaseEntries_AreSkipped_AndAKeptOnlyFileLoads()
    {
        File.WriteAllText(File_, """
            { "kept": [], "approved": [ { "key": "abc", "at": "2026-12-03T18:00:00Z" } ],
              "leases": [ { "channel": "Hiking", "hash": 61, "ownerKey": "abc", "at": "2026-12-03T18:00:00Z" },
                          { "dm": ["!00000002", "!00000001"], "ownerKey": "abc", "at": "2026-12-03T18:00:00Z" } ] }
            """);
        var s = Create();
        Assert.Empty(s.Approved);
        Assert.Empty(s.Leases);
        File.WriteAllText(File_, """{ "kept": [ { "channel": "A", "hash": 1, "by": "!x", "at": "2026-12-03T18:00:00Z" } ] }""");
        Assert.Single(Create().Kept);
    }

    [Fact]
    public void Save_LeavesNoTempFile()
    {
        var s = Create();
        s.AddKept(ConversationId.Channel("A", 1), "!x");
        Assert.False(File.Exists(File_ + ".tmp"));
        Assert.True(File.Exists(File_));
    }

    [Fact]
    public void ConcurrentChanges_AreSafe()
    {
        var s = Create();
        Parallel.For(0, 50, i => s.AddKept(ConversationId.Channel("C" + i, (byte)i), "!x"));
        Assert.Equal(50, s.Kept.Count);
        Assert.Equal(50, Create().Kept.Count);
    }
}
