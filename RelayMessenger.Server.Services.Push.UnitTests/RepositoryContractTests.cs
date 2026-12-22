using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Server.Services.Push.Storage;

namespace RelayMessenger.Server.Services.Push.UnitTests;

/// <summary>The subscription repository contract: every implementation passes these.</summary>
public abstract class SubscriptionRepositoryContract : IDisposable
{
    protected static readonly string Hiking = "ch:7:" + new string('a', 64) + ":Hiking";
    protected static readonly string Other = "ch:1:" + new string('b', 64) + ":Other";

    protected string Dir { get; } = Directory.CreateTempSubdirectory("push-repo-").FullName;

    protected abstract ISubscriptionRepository Create(int maxSubscriptions = MemorySubscriptionRepository.DefaultMaxSubscriptions);

    public void Dispose()
    {
        try { Directory.Delete(Dir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static Subscription Sub(TestBrowser b, string[]? channels = null, bool allDirects = false)
        => new(b.Key, b.Endpoint, b.P256dh, b.Auth, channels ?? [], allDirects, [], DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task Replace_StoresTheWholeRegistration_AndAnEmptyOneRemovesIt()
    {
        var repo = Create();
        var browser = new TestBrowser();
        Assert.True(await repo.ReplaceAsync(Sub(browser, [Hiking]), 10));
        Assert.Equal([Hiking], (await repo.GetByKeyAsync(browser.Key)).Single().Channels);
        Assert.True(await repo.ReplaceAsync(Sub(browser, allDirects: true), 10));
        Assert.Empty((await repo.GetByKeyAsync(browser.Key)).Single().Channels);
        Assert.True(await repo.ReplaceAsync(Sub(browser), 10));
        Assert.Equal(0, await repo.CountAsync());
    }

    [Fact]
    public async Task AnEndpointBelongsToOneKey_AndANewDeviceTakesThePlaceOfTheOneUnheardLongest()
    {
        var repo = Create();
        var a = new TestBrowser("https://fcm.googleapis.com/fcm/send/1");
        var b = new TestBrowser("https://fcm.googleapis.com/fcm/send/1");
        await repo.ReplaceAsync(Sub(a, allDirects: true), 2);
        await repo.ReplaceAsync(Sub(b, allDirects: true), 2);
        Assert.Equal(b.Key, Assert.Single(await repo.GetByKeyAsync(b.Key)).Key);
        Assert.Empty(await repo.GetByKeyAsync(a.Key));

        await repo.ReplaceAsync(Sub(b.WithEndpoint("https://fcm.googleapis.com/fcm/send/2"), allDirects: true), 2);
        // The first browser registers again two days later (its app started): now the second is the one unheard from longest.
        await repo.ReplaceAsync(Sub(b, allDirects: true) with { Added = DateTimeOffset.UnixEpoch.AddDays(2) }, 2);
        Assert.True(await repo.ReplaceAsync(Sub(b.WithEndpoint("https://fcm.googleapis.com/fcm/send/3"), allDirects: true) with { Added = DateTimeOffset.UnixEpoch.AddDays(3) }, 2));
        Assert.Equal(["https://fcm.googleapis.com/fcm/send/1", "https://fcm.googleapis.com/fcm/send/3"], (await repo.GetByKeyAsync(b.Key)).Select(s => s.Endpoint).Order());
    }

    [Fact]
    public async Task AFullRepository_RefusesANewEndpoint_ButNotAChangeOrARemoval()
    {
        var repo = Create(maxSubscriptions: 2);
        var (a, b, c) = (new TestBrowser("https://fcm.googleapis.com/fcm/send/a"), new TestBrowser("https://fcm.googleapis.com/fcm/send/b"), new TestBrowser("https://fcm.googleapis.com/fcm/send/c"));
        await repo.ReplaceAsync(Sub(a, allDirects: true), 10);
        await repo.ReplaceAsync(Sub(b, allDirects: true), 10);
        Assert.False(await repo.ReplaceAsync(Sub(c, allDirects: true), 10));
        Assert.True(await repo.ReplaceAsync(Sub(a, [Hiking]), 10));
        Assert.True(await repo.ReplaceAsync(Sub(b), 10));
        Assert.True(await repo.ReplaceAsync(Sub(c, allDirects: true), 10));
    }

    [Fact]
    public async Task Queries_FindByChannelAndByKey_AndDropsFollowTheEndpoint()
    {
        var repo = Create();
        var a = new TestBrowser("https://fcm.googleapis.com/fcm/send/a");
        var b = new TestBrowser("https://fcm.googleapis.com/fcm/send/b");
        await repo.ReplaceAsync(Sub(a, [Hiking], allDirects: true), 10);
        await repo.ReplaceAsync(Sub(b, [Hiking, Other]), 10);
        Assert.Equal(2, (await repo.GetForChannelAsync(Hiking)).Count);
        Assert.Single(await repo.GetForChannelAsync(Other));
        Assert.Empty(await repo.GetForChannelAsync("ch:7:" + new string('f', 64) + ":Hiking"));
        Assert.Equal(a.Endpoint, Assert.Single(await repo.GetByKeyAsync(a.Key)).Endpoint);
        Assert.Equal(b.Endpoint, Assert.Single(await repo.GetByKeyAsync(b.Key)).Endpoint);

        await repo.RemoveAsync(a.Key, "https://elsewhere.example");
        Assert.Equal(2, await repo.CountAsync());
        await repo.RemoveAsync(a.Key, a.Endpoint);
        await repo.DropEndpointAsync(b.Endpoint);
        Assert.Equal(0, await repo.CountAsync());
    }
}

public sealed class MemorySubscriptionRepositoryTests : SubscriptionRepositoryContract
{
    protected override ISubscriptionRepository Create(int maxSubscriptions) => new MemorySubscriptionRepository(maxSubscriptions);
}

public sealed class JsonSubscriptionRepositoryTests : SubscriptionRepositoryContract
{
    [Fact]
    public async Task AChangeThatCannotBeSaved_ChangesNothing()
    {
        var repo = Create(10);
        var browser = new TestBrowser();
        await repo.ReplaceAsync(Whole(browser), 10);
        Directory.CreateDirectory(File_ + ".tmp"); // the write fails, as on a full disk
        await Assert.ThrowsAnyAsync<Exception>(() => repo.RemoveAsync(browser.Key, browser.Endpoint));
        Assert.Equal(1, await repo.CountAsync());
        Directory.Delete(File_ + ".tmp");
        await repo.RemoveAsync(browser.Key, browser.Endpoint);
        Assert.Equal(0, await Create(10).CountAsync());
    }

    [Fact]
    public async Task TheSameRegistrationAgain_IsNotWrittenAgain_UntilADayLater()
    {
        var repo = Create(10);
        var browser = new TestBrowser();
        await repo.ReplaceAsync(Whole(browser), 10);
        File.Delete(File_);
        await repo.ReplaceAsync(Whole(browser) with { Added = DateTimeOffset.UnixEpoch.AddHours(3) }, 10);
        Assert.False(File.Exists(File_));
        await repo.ReplaceAsync(Whole(browser) with { Added = DateTimeOffset.UnixEpoch.AddDays(1) }, 10);
        Assert.True(File.Exists(File_));
    }

    private static Subscription Whole(TestBrowser b) => new(b.Key, b.Endpoint, b.P256dh, b.Auth, [Hiking], true, [], DateTimeOffset.UnixEpoch);

    private string File_ => Path.Combine(Dir, "subscriptions.json");

    protected override ISubscriptionRepository Create(int maxSubscriptions) => new JsonSubscriptionRepository(File_, NullLogger.Instance, maxSubscriptions);

    [Fact]
    public async Task Subscriptions_SurviveARestart()
    {
        var log = new LogCapture();
        var browser = new TestBrowser();
        var repo = new JsonSubscriptionRepository(File_, log);
        await repo.ReplaceAsync(new Subscription(browser.Key, browser.Endpoint, browser.P256dh, browser.Auth, [Hiking], true, [new string('c', 64)], DateTimeOffset.UnixEpoch), 10);

        var json = await File.ReadAllTextAsync(File_);
        foreach (var name in new[] { "\"key\"", "\"endpoint\"", "\"p256dh\"", "\"auth\"", "\"channels\"", "\"allDirects\"", "\"mutedDirects\"", "\"added\"" })
            Assert.Contains(name, json);
        var read = Assert.Single(await new JsonSubscriptionRepository(File_, log).GetByKeyAsync(browser.Key));
        Assert.Equal((browser.Endpoint, browser.Node, true), (read.Endpoint, read.Node(), read.AllDirects));
        Assert.Equal([new string('c', 64)], read.MutedDirects);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(File_));

        await File.WriteAllTextAsync(File_, """[ null, { "key": "short" } ]""");
        Assert.Equal(0, await new JsonSubscriptionRepository(File_, log).CountAsync());
        await File.WriteAllTextAsync(File_, "{ broken");
        Assert.Equal(0, await new JsonSubscriptionRepository(File_, log).CountAsync());
        Assert.Contains(log.Messages, m => m.Contains("Cannot read the subscriptions"));
    }
}
