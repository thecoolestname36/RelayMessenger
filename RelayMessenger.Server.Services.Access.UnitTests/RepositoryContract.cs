using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Server.Services.Access.Storage;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>
/// What every <see cref="IAccessRepository"/> must do. The tests run against the interface, so the SQLite implementation of
/// the next refactor reuses them by deriving from this class (docs/relay-services-plan.md storage rules).
/// </summary>
public abstract class RepositoryContract
{
    internal abstract IAccessRepository Create();

    private static ApprovedUser User(TestIdentity who, string label = "Alice", long at = 1000) => new(who.Key, label, "!0a0b0c0d", at);

    [Fact]
    public async Task StartsEmpty()
    {
        var repo = Create();
        Assert.Empty(await repo.GetApprovedAsync());
        Assert.Null(await repo.FindApprovedAsync("nobody"));
    }

    [Fact]
    public async Task Add_Finds_Lists_AndRefusesAKeyTwice()
    {
        var repo = Create();
        var alice = new TestIdentity();
        var carol = new TestIdentity();
        Assert.True(await repo.AddApprovedAsync(User(carol, "Carol", at: 2000)));
        Assert.True(await repo.AddApprovedAsync(User(alice, at: 1000)));
        Assert.False(await repo.AddApprovedAsync(User(alice, "Other")));

        var found = await repo.FindApprovedAsync(alice.Key);
        Assert.Equal(("Alice", "!0a0b0c0d", 1000L, alice.Node), (found!.Label, found.By, found.AtMs, found.Node));
        Assert.Equal([alice.Key, carol.Key], (await repo.GetApprovedAsync()).Select(a => a.Key)); // oldest first
    }

    [Fact]
    public async Task Remove_DropsOnlyThatKey_AndSaysWhetherItWasThere()
    {
        var repo = Create();
        var alice = new TestIdentity();
        var carol = new TestIdentity();
        await repo.AddApprovedAsync(User(alice));
        await repo.AddApprovedAsync(User(carol));
        Assert.True(await repo.RemoveApprovedAsync(alice.Key));
        Assert.False(await repo.RemoveApprovedAsync(alice.Key));
        Assert.Null(await repo.FindApprovedAsync(alice.Key));
        Assert.NotNull(await repo.FindApprovedAsync(carol.Key));
    }

    [Fact]
    public async Task ConcurrentChanges_AreSafe()
    {
        var repo = Create();
        var people = Enumerable.Range(0, 40).Select(_ => new TestIdentity()).ToArray();
        await Task.WhenAll(people.Select(p => repo.AddApprovedAsync(User(p))));
        Assert.Equal(40, (await repo.GetApprovedAsync()).Count);
        await Task.WhenAll(people.Take(20).Select(p => repo.RemoveApprovedAsync(p.Key)));
        Assert.Equal(20, (await repo.GetApprovedAsync()).Count);
    }
}

public sealed class MemoryRepositoryTests : RepositoryContract
{
    internal override IAccessRepository Create() => new MemoryAccessRepository();
}

public sealed class JsonRepositoryTests : RepositoryContract, IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "access-json-" + Guid.NewGuid().ToString("N"));
    private string File_ => Path.Combine(_dir, "access.json");

    public JsonRepositoryTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    internal override IAccessRepository Create() => new JsonAccessRepository(File_, NullLogger.Instance);

    [Fact]
    public async Task Approvals_SurviveARestart_ThroughTheFile()
    {
        var alice = new TestIdentity();
        await Create().AddApprovedAsync(new ApprovedUser(alice.Key, "Alice", "!0a0b0c0d", 1234));

        var again = await Create().FindApprovedAsync(alice.Key);
        Assert.Equal(("Alice", "!0a0b0c0d", 1234L), (again!.Label, again.By, again.AtMs));
        Assert.DoesNotContain(".tmp", string.Join(",", Directory.GetFiles(_dir)));
        Assert.Equal(alice.Key, System.Text.Json.JsonDocument.Parse(File.ReadAllText(File_)).RootElement.GetProperty("approved")[0].GetProperty("key").GetString());
    }

    [Fact]
    public async Task AChangeThatCannotBeSaved_ChangesNothing_AndCanBeTriedAgain()
    {
        var alice = new TestIdentity();
        var carol = new TestIdentity();
        var repo = Create();
        await repo.AddApprovedAsync(new ApprovedUser(alice.Key, "Alice", "!0a0b0c0d", 1));

        Directory.CreateDirectory(File_ + ".tmp"); // the write fails, as on a full disk
        await Assert.ThrowsAnyAsync<Exception>(() => repo.RemoveApprovedAsync(alice.Key));
        await Assert.ThrowsAnyAsync<Exception>(() => repo.AddApprovedAsync(new ApprovedUser(carol.Key, "Carol", "!0a0b0c0d", 2)));
        Assert.Equal([alice.Key], (await repo.GetApprovedAsync()).Select(a => a.Key)); // as the file says

        Directory.Delete(File_ + ".tmp");
        Assert.True(await repo.RemoveApprovedAsync(alice.Key));
        Assert.Empty(await Create().GetApprovedAsync());
    }

    [Fact]
    public async Task ACorruptFile_IsMovedToBad_AndStartsEmpty()
    {
        File.WriteAllText(File_, "{ this is not json");
        Assert.Empty(await Create().GetApprovedAsync());
        Assert.False(File.Exists(File_));
        Assert.Equal("{ this is not json", File.ReadAllText(File_ + ".bad"));
    }

    [Fact]
    public async Task InvalidEntries_AreSkipped()
    {
        var alice = new TestIdentity();
        File.WriteAllText(File_, $$"""
            { "approved": [
                { "key": "not a key", "label": "x", "by": "!1", "at": 1 },
                { "label": "no key", "at": 1 },
                { "key": "{{alice.Key}}", "label": "Alice", "by": "!0a0b0c0d", "at": 5 },
                { "key": "{{alice.Key}}", "label": "twice", "by": "!0a0b0c0d", "at": 6 },
                42
            ] }
            """);
        var only = Assert.Single(await Create().GetApprovedAsync());
        Assert.Equal(("Alice", 5L), (only.Label, only.AtMs));
    }
}
