using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Server.Services.Push.Storage;

namespace RelayMessenger.Server.Services.Push.UnitTests;

/// <summary>The lease repository contract: every implementation (and the later SQLite one) passes these.</summary>
public abstract class PushLeaseRepositoryContract : IDisposable
{
    private const string Hiking = "ch:7:0123456789abcdef:Hiking";
    private const string HikingOther = "ch:8:fedcba9876543210:Hiking";
    private const string Medium = "ch:9:0000000000000001:MediumFast";

    protected string Dir { get; } = Directory.CreateTempSubdirectory("push-repo-").FullName;

    protected abstract IPushLeaseRepository Create();

    public void Dispose()
    {
        try { Directory.Delete(Dir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task AddLease_IsAddIfNew_PerConversationAndOwner()
    {
        var repo = Create();
        Assert.True(await repo.AddLeaseAsync(new PushLease(Hiking, "a", 1)));
        Assert.False(await repo.AddLeaseAsync(new PushLease(Hiking, "a", 2)));
        Assert.True(await repo.AddLeaseAsync(new PushLease(Hiking, "b", 3)));
        Assert.True(await repo.AddLeaseAsync(new PushLease(Medium, "a", 4)));
        Assert.Equal(2, await repo.CountByOwnerAsync("a"));
        Assert.Equal([Hiking, Medium], (await repo.GetByOwnerAsync("a")).Select(l => l.Conversation).Order());
        Assert.Equal(["a", "b"], (await repo.GetByConversationAsync(Hiking)).Select(l => l.OwnerKey).Order());
        Assert.Equal(3, (await repo.GetAllAsync()).Count);
        Assert.Equal([Hiking, Medium], (await repo.GetLeasedConversationsAsync()).Order());
    }

    [Fact]
    public async Task Removes_ReportWhatTheyRemoved()
    {
        var repo = Create();
        await repo.AddLeaseAsync(new PushLease(Hiking, "a", 1));
        await repo.AddLeaseAsync(new PushLease(Medium, "a", 1));
        await repo.AddLeaseAsync(new PushLease(Hiking, "b", 1));
        Assert.False(await repo.RemoveLeaseAsync(Hiking, "nobody"));
        Assert.True(await repo.RemoveLeaseAsync(Hiking, "b"));
        Assert.Equal([Hiking, Medium], (await repo.RemoveByOwnerAsync("a")).Order());
        Assert.Empty(await repo.RemoveByOwnerAsync("a"));
        await repo.AddLeaseAsync(new PushLease(Hiking, "a", 1));
        await repo.AddLeaseAsync(new PushLease(Hiking, "b", 1));
        Assert.Equal(2, await repo.RemoveByConversationAsync(Hiking));
        Assert.Empty(await repo.GetAllAsync());
    }

    [Fact]
    public async Task Keys_AreStoredPerConversation_AndFoundByName()
    {
        var repo = Create();
        await repo.SetKeyAsync(Hiking, [1, 2, 3]);
        await repo.SetKeyAsync(HikingOther, [4, 5, 6]);
        await repo.SetKeyAsync(Medium, [7]);
        Assert.Equal([1, 2, 3], await repo.GetKeyAsync(Hiking));
        Assert.Null(await repo.GetKeyAsync("ch:1:0000000000000002:None"));
        Assert.Equal([Hiking, HikingOther], (await repo.GetKeysByNameAsync("Hiking")).Select(k => k.Conversation).Order());
        Assert.Empty(await repo.GetKeysByNameAsync("hiking"));
        Assert.True(await repo.RemoveKeyAsync(Hiking));
        Assert.False(await repo.RemoveKeyAsync(Hiking));
        Assert.Null(await repo.GetKeyAsync(Hiking));
        Assert.Equal([HikingOther], (await repo.GetKeysByNameAsync("Hiking")).Select(k => k.Conversation));
    }

    [Fact]
    public async Task AReturnedKey_CannotChangeTheStoredOne()
    {
        var repo = Create();
        await repo.SetKeyAsync(Hiking, [1, 2, 3]);
        (await repo.GetKeyAsync(Hiking))![0] = 99;
        Assert.Equal([1, 2, 3], await repo.GetKeyAsync(Hiking));
    }
}

public sealed class MemoryPushLeaseRepositoryTests : PushLeaseRepositoryContract
{
    protected override IPushLeaseRepository Create() => new MemoryPushLeaseRepository();
}

public sealed class JsonPushLeaseRepositoryTests : PushLeaseRepositoryContract
{
    private string File_ => Path.Combine(Dir, "push.json");

    protected override IPushLeaseRepository Create() => new JsonPushLeaseRepository(File_, NullLogger.Instance);

    [Fact]
    public async Task LeasesAndKeys_SurviveARestart_InAnOwnerOnlyFile()
    {
        var repo = Create();
        await repo.AddLeaseAsync(new PushLease("ch:7:0123456789abcdef:Hiking", "a", 5));
        await repo.SetKeyAsync("ch:7:0123456789abcdef:Hiking", [1, 2, 3]);

        var again = Create();
        Assert.Equal(new PushLease("ch:7:0123456789abcdef:Hiking", "a", 5), Assert.Single(await again.GetAllAsync()));
        Assert.Equal([1, 2, 3], await again.GetKeyAsync("ch:7:0123456789abcdef:Hiking"));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(File_));

        await File.WriteAllTextAsync(File_, "{ broken");
        Assert.Empty(await Create().GetAllAsync()); // starts empty rather than failing
    }
}

public abstract class SubscriptionRepositoryContract : IDisposable
{
    protected string Dir { get; } = Directory.CreateTempSubdirectory("push-repo-").FullName;

    protected abstract ISubscriptionRepository Create();

    public void Dispose()
    {
        try { Directory.Delete(Dir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static Subscription Sub(TestBrowser b, StoredChannel[]? channels = null, bool allDirects = false)
        => new(b.Key, b.Endpoint, b.P256dh, b.Auth, channels ?? [], allDirects, [], DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task Replace_StoresTheWholeRegistration_AndAnEmptyOneRemovesIt()
    {
        var repo = Create();
        var browser = new TestBrowser();
        Assert.True(await repo.ReplaceAsync(Sub(browser, [new("Hiking", "ch:7:0123456789abcdef:Hiking")]), 10));
        Assert.Equal(["Hiking"], (await repo.GetByKeyAsync(browser.Key)).Single().Channels.Select(c => c.Name));
        Assert.True(await repo.ReplaceAsync(Sub(browser, allDirects: true), 10));
        Assert.Empty((await repo.GetByKeyAsync(browser.Key)).Single().Channels);
        Assert.True(await repo.ReplaceAsync(Sub(browser), 10));
        Assert.Equal(0, await repo.CountAsync());
    }

    [Fact]
    public async Task AnEndpointBelongsToOneKey_AndAKeyHasAtMostN()
    {
        var repo = Create();
        var a = new TestBrowser("https://fcm.googleapis.com/fcm/send/1");
        var b = new TestBrowser("https://fcm.googleapis.com/fcm/send/1");
        await repo.ReplaceAsync(Sub(a, allDirects: true), 2);
        await repo.ReplaceAsync(Sub(b, allDirects: true), 2);
        Assert.Equal(b.Key, Assert.Single(await repo.GetForDirectsAsync(b.Node)).Key);
        Assert.Empty(await repo.GetForDirectsAsync(a.Node));

        await repo.ReplaceAsync(Sub(b.WithEndpoint("https://fcm.googleapis.com/fcm/send/2"), allDirects: true), 2);
        Assert.False(await repo.ReplaceAsync(Sub(b.WithEndpoint("https://fcm.googleapis.com/fcm/send/3"), allDirects: true), 2));
        Assert.Equal(2, await repo.CountAsync());
        Assert.True(await repo.ReplaceAsync(Sub(b.WithEndpoint("https://fcm.googleapis.com/fcm/send/2")), 2)); // removing is always possible
    }

    [Fact]
    public async Task Queries_FindByChannelAndByDirectNode_AndDropsFollowTheEndpoint()
    {
        var repo = Create();
        var a = new TestBrowser("https://fcm.googleapis.com/fcm/send/a");
        var b = new TestBrowser("https://fcm.googleapis.com/fcm/send/b");
        await repo.ReplaceAsync(Sub(a, [new("Hiking", "ch:7:0123456789abcdef:Hiking")], allDirects: true), 10);
        await repo.ReplaceAsync(Sub(b, [new("Hiking", "ch:7:0123456789abcdef:Hiking"), new("Other", "ch:1:0000000000000001:Other")]), 10);
        Assert.Equal(2, (await repo.GetForChannelAsync("ch:7:0123456789abcdef:Hiking")).Count);
        Assert.Single(await repo.GetForChannelAsync("ch:1:0000000000000001:Other"));
        Assert.Empty(await repo.GetForChannelAsync("ch:7:ffffffffffffffff:Hiking"));
        Assert.Equal(a.Endpoint, Assert.Single(await repo.GetForDirectsAsync(a.Node)).Endpoint);
        Assert.Empty(await repo.GetForDirectsAsync(b.Node)); // b did not ask for DMs

        await repo.RemoveAsync(a.Key, "https://elsewhere.example");
        Assert.Equal(2, await repo.CountAsync());
        await repo.RemoveAsync(a.Key, a.Endpoint);
        await repo.DropEndpointAsync(b.Endpoint);
        Assert.Equal(0, await repo.CountAsync());
    }
}

public sealed class MemorySubscriptionRepositoryTests : SubscriptionRepositoryContract
{
    protected override ISubscriptionRepository Create() => new MemorySubscriptionRepository();
}

public sealed class JsonSubscriptionRepositoryTests : SubscriptionRepositoryContract
{
    private string File_ => Path.Combine(Dir, "subscriptions.json");

    protected override ISubscriptionRepository Create() => new JsonSubscriptionRepository(File_, NullLogger.Instance);

    [Fact]
    public async Task Subscriptions_SurviveARestart()
    {
        var log = new LogCapture();
        var browser = new TestBrowser();
        var repo = new JsonSubscriptionRepository(File_, log);
        await repo.ReplaceAsync(new Subscription(browser.Key, browser.Endpoint, browser.P256dh, browser.Auth, [new("Hiking", "ch:7:0123456789abcdef:Hiking")], true, [5], DateTimeOffset.UnixEpoch), 10);

        var json = await File.ReadAllTextAsync(File_);
        foreach (var name in new[] { "\"key\"", "\"endpoint\"", "\"p256dh\"", "\"auth\"", "\"channels\"", "\"conversation\"", "\"allDirects\"", "\"mutedDirects\"", "\"added\"" })
            Assert.Contains(name, json);
        var read = Assert.Single(await new JsonSubscriptionRepository(File_, log).GetByKeyAsync(browser.Key));
        Assert.Equal((browser.Endpoint, browser.Node, true), (read.Endpoint, read.Node(), read.AllDirects));
        Assert.Equal([5u], read.MutedDirects);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(File_));

        await File.WriteAllTextAsync(File_, """[ null, { "key": "short" } ]""");
        Assert.Equal(0, await new JsonSubscriptionRepository(File_, log).CountAsync());
        await File.WriteAllTextAsync(File_, "{ broken");
        Assert.Equal(0, await new JsonSubscriptionRepository(File_, log).CountAsync());
        Assert.Contains(log.Messages, m => m.Contains("Cannot read the subscriptions"));
    }
}
