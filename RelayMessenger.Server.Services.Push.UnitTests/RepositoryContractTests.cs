using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Server.Services.Push.Storage;

namespace RelayMessenger.Server.Services.Push.UnitTests;

/// <summary>The subscription repository contract: every implementation passes these.</summary>
public abstract class SubscriptionRepositoryContract : IDisposable
{
    protected static readonly string Hiking = "ch:7:" + new string('a', 64) + ":Hiking";
    protected static readonly string Other = "ch:1:" + new string('b', 64) + ":Other";

    protected string Dir { get; } = Directory.CreateTempSubdirectory("push-repo-").FullName;

    protected abstract ISubscriptionRepository Create();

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
    public async Task AnEndpointBelongsToOneKey_AndAKeyHasAtMostN()
    {
        var repo = Create();
        var a = new TestBrowser("https://fcm.googleapis.com/fcm/send/1");
        var b = new TestBrowser("https://fcm.googleapis.com/fcm/send/1");
        await repo.ReplaceAsync(Sub(a, allDirects: true), 2);
        await repo.ReplaceAsync(Sub(b, allDirects: true), 2);
        Assert.Equal(b.Key, Assert.Single(await repo.GetByKeyAsync(b.Key)).Key);
        Assert.Empty(await repo.GetByKeyAsync(a.Key));

        await repo.ReplaceAsync(Sub(b.WithEndpoint("https://fcm.googleapis.com/fcm/send/2"), allDirects: true), 2);
        Assert.False(await repo.ReplaceAsync(Sub(b.WithEndpoint("https://fcm.googleapis.com/fcm/send/3"), allDirects: true), 2));
        Assert.Equal(2, await repo.CountAsync());
        Assert.True(await repo.ReplaceAsync(Sub(b.WithEndpoint("https://fcm.googleapis.com/fcm/send/2")), 2)); // removing is always possible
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
