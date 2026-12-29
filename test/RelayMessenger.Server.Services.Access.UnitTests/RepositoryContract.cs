using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Server.Services.Access.Storage;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>
/// What every <see cref="IApprovalRepository"/> must do. The tests run against the interface, so an SQLite implementation can reuse them by
/// deriving from this class (docs/relay-services-plan.md storage rules).
/// </summary>
public abstract class RepositoryContract
{
    internal abstract IApprovalRepository Create();

    internal static Decision Message(bool approved = true, long at = 1000)
        => new(ApprovalKinds.History, [KeyedConversationId.Direct(new TestIdentity().PublicKey, new TestIdentity().PublicKey)], approved, "!0a0b0c0d", at);

    [Fact]
    public async Task StartsEmpty() => Assert.Empty(await Create().GetAsync());

    [Fact]
    public async Task Save_ReplacesTheWholeList_AndItIsOneInstanceUntilTheNext()
    {
        var repo = Create();
        var (first, second) = (Message(), Message(approved: false));
        await repo.SaveAsync([first, second]);
        var saved = await repo.GetAsync();
        Assert.Equal([first, second], saved);
        Assert.Same(saved, await repo.GetAsync());

        await repo.SaveAsync([second]);
        Assert.Equal([second], await repo.GetAsync());
        Assert.Equal(2, saved.Count);
    }

    [Fact]
    public async Task ACancelledSave_ChangesNothing()
    {
        var repo = Create();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repo.SaveAsync([Message()], new CancellationToken(canceled: true)));
        Assert.Empty(await repo.GetAsync());
    }
}

public sealed class MemoryRepositoryTests : RepositoryContract
{
    internal override IApprovalRepository Create() => new MemoryApprovalRepository([]);
}

public sealed class JsonRepositoryTests : RepositoryContract, IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "access-json-" + Guid.NewGuid().ToString("N"));
    private string File_ => Path.Combine(_dir, "approvals.json");

    public JsonRepositoryTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    internal override IApprovalRepository Create() => new JsonApprovalRepository(File_, NullLogger.Instance);

    private static KeyedConversationId Id(string text) => KeyedConversationId.TryParse(text, out var id) ? id : throw new ArgumentException(text);

    [Fact]
    public async Task Answers_SurviveARestart_ThroughTheFile()
    {
        var hikers = new TestChannel("Hik:ers");
        var broadcast = new Decision(ApprovalKinds.Broadcast, [Id(hikers.Direct), Id(hikers.Broadcast)], true, "!0a0b0c0d", 1234, 0);
        var message = Message(approved: false, at: 5678);
        await Create().SaveAsync([broadcast, message]);

        var again = await Create().GetAsync();
        Assert.Equal([(broadcast.What, true, broadcast.By, 1234L, 0), (message.What, false, message.By, 5678L, null)], again.Select(d => (d.What, d.Approved, d.By, d.AtMs, d.Number)));
        Assert.Equal(broadcast.Sides, again[0].Sides);
        Assert.Equal(message.Sides, again[1].Sides);
        Assert.DoesNotContain(".tmp", string.Join(",", Directory.GetFiles(_dir)));

        var entry = JsonDocument.Parse(File.ReadAllText(File_)).RootElement.GetProperty("decisions")[0];
        Assert.Equal([hikers.Direct, hikers.Broadcast], entry.GetProperty("conversations").EnumerateArray().Select(e => e.GetString()!));
    }

    [Fact]
    public async Task AChangeThatCannotBeSaved_ChangesNothing_AndCanBeTriedAgain()
    {
        var first = Message();
        var repo = Create();
        await repo.SaveAsync([first]);

        Directory.CreateDirectory(File_ + ".tmp"); // the write fails, as on a full disk
        await Assert.ThrowsAnyAsync<Exception>(() => repo.SaveAsync([]));
        Assert.Equal([first], await repo.GetAsync()); // as the file says

        Directory.Delete(File_ + ".tmp");
        await repo.SaveAsync([]);
        Assert.Empty(await Create().GetAsync());
    }

    [Fact]
    public async Task ACorruptFile_IsMovedToBad_AndStartsEmpty()
    {
        foreach (var text in new[] { "{ this is not json", "[]" })
        {
            File.WriteAllText(File_, text);
            Assert.Empty(await Create().GetAsync());
            Assert.False(File.Exists(File_));
            Assert.Equal(text, File.ReadAllText(File_ + ".bad"));
        }
    }

    /// <summary>History deletes what is no longer approved, so "nothing is approved" must never stand for "I could not read it".</summary>
    [Fact]
    public async Task AFileThatCannotBeReadJustNow_Throws_AndIsLeftAsItIs()
    {
        await Create().SaveAsync([Message()]);
        using (new FileStream(File_, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) // locked: File.ReadAllText fails with an IOException
            Assert.ThrowsAny<IOException>(() => Create());
        Assert.Single(await Create().GetAsync());
        Assert.False(File.Exists(File_ + ".bad"));
    }

    [Fact]
    public async Task PeerNodes_SurviveARestart_EachWithItsKey()
    {
        var message = KeyedConversationId.Direct(new TestIdentity().PublicKey, new TestIdentity().PublicKey);
        PeerNode[] nodes = [new(message.KeyHi!, 0x2601), new(message.KeyLo!, 0xfedcba98)];
        await Create().SaveAsync([new Decision(ApprovalKinds.Broadcast, [message], true, "!0a0b0c0d", 1, PeerNodes: nodes)]);
        Assert.Equal(nodes, Assert.Single(await Create().GetAsync()).PeerNodes!);
        Assert.Contains("\"!00002601\"", File.ReadAllText(File_));
    }

    [Fact]
    public async Task AThumbprint_SurvivesARestart()
    {
        var hikers = new TestChannel("Hikers");
        await Create().SaveAsync([new Decision(ApprovalKinds.History, [Id(hikers.Direct)], true, "!0a0b0c0d", 1, Thumbprint: hikers.Thumbprint)]);
        Assert.Equal(hikers.Thumbprint, Assert.Single(await Create().GetAsync()).Thumbprint);
    }

    [Fact]
    public async Task InvalidEntries_AreSkipped_SoThatNoneOfThemApprovesAnything()
    {
        var hikers = new TestChannel("Hikers");
        var ridge = new TestChannel("Ridge");
        var message = KeyedConversationId.Direct(new TestIdentity().PublicKey, new TestIdentity().PublicKey);
        string Peers(string key, string node, string again = "") => $$""", "peerNodes": [{ "key": "{{key}}", "node": "{{node}}" }{{again}}]""";
        static string Entry(string what, string ids, string approved = "true", string more = "") => $$"""{ "what": "{{what}}", "conversations": [{{ids}}], "approved": {{approved}}, "by": "!0a0b0c0d", "at": 5{{more}} }""";
        string[] bad =
        [
            "42", "{}",
            Entry("mail", $"\"{ridge.Direct}\""),
            Entry("history", ""),
            Entry("history", "\"junk\""),
            Entry("history", "7"),
            Entry("history", $"\"{ridge.Direct}\", \"{hikers.Direct}\""), // two channels
            Entry("history", $"\"{ridge.Broadcast}\""), // what radios write alone is no channel
            Entry("history", $"\"{ridge.Direct}\"", "\"yes\""),
            Entry("history", $"\"{ridge.Direct}\"", more: ", \"number\": 1"),
            Entry("broadcast", $"\"{ridge.Direct}\", \"{ridge.Broadcast}\""), // no number
            Entry("broadcast", $"\"{ridge.Direct}\", \"{ridge.Broadcast}\"", more: ", \"number\": 8"),
            Entry("broadcast", $"\"{ridge.Direct}\"", more: ", \"number\": 1"), // no side the relay could ask about
            $$"""{ "what": "history", "conversations": ["{{ridge.Direct}}"], "approved": true, "by": "!0a0b0c0d" }""",
            Entry("broadcast", $"\"{message}\"", more: Peers(new string('a', 64), "!00002601")), // neither of the two
            Entry("broadcast", $"\"{message}\"", more: Peers(message.KeyLo!, "!ffffffff")),
            Entry("broadcast", $"\"{message}\"", more: Peers(message.KeyLo!, "2601")),
            Entry("broadcast", $"\"{message}\"", more: Peers(message.KeyLo!, "!00002601", $", {{ \"key\": \"{message.KeyLo}\", \"node\": \"!00002602\" }}")), // two for one key
            Entry("broadcast", $"\"{message}\"", more: ", \"peerNodes\": 7"),
            Entry("history", $"\"{message}\"", more: Peers(message.KeyLo!, "!00002601")),
            Entry("broadcast", $"\"{ridge.Direct}\", \"{ridge.Broadcast}\"", more: ", \"number\": 1" + Peers(message.KeyLo!, "!00002601")),
            Entry("history", $"\"{ridge.Direct}\"", more: ", \"thumbprint\": \"ridge\""),
            Entry("history", $"\"{ridge.Direct}\"", more: ", \"thumbprint\": 7"),
            Entry("history", $"\"{message}\"", more: $", \"thumbprint\": \"{ridge.Thumbprint}\""), // no channel
        ];
        var good = Entry("history", $"\"{hikers.Direct}\"", "false");
        var twice = Entry("history", $"\"{hikers.Direct}\", \"{hikers.Broadcast}\"");
        File.WriteAllText(File_, $$"""{ "decisions": [ {{string.Join(", ", bad)}}, {{good}}, {{twice}} ] }""");

        var only = Assert.Single(await Create().GetAsync());
        Assert.Equal((ApprovalKinds.History, false, 5L), (only.What, only.Approved, only.AtMs));
        Assert.Equal([Id(hikers.Direct)], only.Sides);
    }
}
