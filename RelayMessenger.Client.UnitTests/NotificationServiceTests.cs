using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class NotificationServiceTests
{
    private const string Key = "abcdefghijklmnop";
    private const string Key2 = "ponmlkjihgfedcba";

    private readonly List<string> _log = [];
    private readonly FakeInterop _browser;
    private readonly FakePushService _push;
    private readonly Storage _storage;
    private readonly ChannelService _channels;
    private readonly AppNavigationState _nav = new();
    private readonly MeshIdentityService _identity;

    public NotificationServiceTests()
    {
        _browser = new FakeInterop(_log);
        _push = new FakePushService
        {
            Log = _log,
            Channels = { ["One"] = ("AQ==", Key), ["Two"] = ("AQ==", Key), ["Three"] = ("AQ==", Key) },
        };
        _storage = new Storage(_log);
        _channels = new ChannelService(_storage, NullLogger<ChannelService>.Instance);
        _identity = new MeshIdentityService(_storage, NullLogger<MeshIdentityService>.Instance);
    }

    private NotificationService Service(string url = FakePushService.Url)
        => new(FakePushService.Options(url), _push.Client(), _browser, _channels, _identity, _nav,
            NullLogger<NotificationService>.Instance);

    private void Saved(params ChannelConfig[] channels) => _storage.Items["mesh_channels"] = JsonSerializer.Serialize(channels.ToList());

    private static ChannelConfig Channel(string name, bool notify = false, string? key = Key)
        => new(name, "AQ==", Notify: notify, PushKey: key);

    private async Task<NotificationService> Started()
    {
        var service = Service();
        await service.StartAsync();
        await service.IdleAsync();
        return service;
    }

    // What Save does to the switch: the service follows the saved channels.
    private Task Switch(string name, bool on)
        => _channels.SaveAsync(_channels.Configs.Select(c => c.Name == name ? c with { Notify = on } : c).ToList());

    private IEnumerable<string> Sent() => _push.Subscribes[^1].Channels.Select(c => c.Name);

    [Fact]
    public async Task WithoutAUrl_NothingIsAskedOfTheBrowserOrTheService()
    {
        Saved(Channel("One", notify: true));
        var service = Service(url: "");
        var changes = 0;
        service.OnChanged += () => changes++;

        await service.StartAsync();
        await service.RefreshAsync();
        await service.CheckAsync(Channel("One"));
        service.RequestPermissionFor(Channel("One", notify: true));
        await service.RequestPermissionAsync();
        await service.OpenAsync("c:One");
        await service.IdleAsync();

        Assert.False(service.IsAvailable);
        Assert.False(service.StartsOn(Key));
        Assert.Null(_nav.OpenThread);
        Assert.Equal(0, changes);
        Assert.Empty(_log);
        Assert.Empty(_push.Calls);
    }

    [Theory]
    [InlineData("ios", true)]
    [InlineData("desktop", true)]
    [InlineData("android", false)]
    public async Task NotSupported_NoHttpAtAll(string device, bool supported)
    {
        _browser.Env = new NotificationEnv(supported, "granted", device);
        Saved(Channel("One", notify: true));

        var service = await Started();
        await service.CheckAsync(Channel("One"));
        service.RequestPermissionFor(Channel("One", notify: true));
        await service.RequestPermissionAsync();
        await service.RefreshAsync();
        await service.IdleAsync();

        Assert.False(service.IsSupported);
        Assert.Empty(_push.Calls);
        Assert.DoesNotContain("request", _log);
    }

    [Fact]
    public async Task Start_DoesNotWaitForTheService()
    {
        _browser.Env = new NotificationEnv(true, "granted", "android");
        _push.Hold = new TaskCompletionSource();
        Saved(Channel("One", notify: true));
        var service = Service();

        var start = service.StartAsync();
        await start.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(service.IsSupported);
        Assert.True(service.StartsOn(Key));
        Assert.Equal(KeyCheck.Checking, service.CheckOf(Channel("One")));
        _push.Hold.SetResult();
        await service.IdleAsync();
        Assert.Equal(KeyCheck.Accepted, service.CheckOf(Channel("One")));
    }

    [Fact]
    public async Task Load_RegistersEverySwitchedOnChannelWithAKey()
    {
        _browser.Env = new NotificationEnv(true, "granted", "android");
        Saved(Channel("One", notify: true), Channel("Two", notify: true), Channel("Three"),
            Channel("NoKey", notify: true, key: null));

        var service = await Started();

        Assert.Equal(["One", "Two"], Sent());
        Assert.Single(_push.Subscribes);
        Assert.Equal(FakePushService.VapidKey, _browser.SubscribedWith);
        Assert.True(service.IsRegistered(Channel("One", notify: true)));
        Assert.False(service.IsRegistered(Channel("Three")));
        Assert.Equal(KeyCheck.Accepted, service.CheckOf(Channel("Three"))); // checked though off
        Assert.Equal(KeyCheck.None, service.CheckOf(Channel("NoKey", key: null)));

        // Back in front with nothing changed: not sent again.
        await service.RefreshAsync();
        await service.IdleAsync();
        Assert.Single(_push.Subscribes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a key")]
    public async Task ASavedChannelWithoutAUsableKey_LoadsSwitchedOff(string? key)
    {
        Saved(Channel("One", notify: true, key: key), Channel("Two", notify: true));

        await _channels.EnsureLoadedAsync();

        Assert.False(_channels.Find("One")!.Notify);
        Assert.Null(_channels.Find("One")!.PushKey);
        Assert.True(_channels.Find("Two")!.Notify);
    }

    [Fact]
    public async Task AStoredKeyAlone_IsCheckedButNeverSubscribed()
    {
        _browser.Env = new NotificationEnv(true, "granted", "android");
        Saved(Channel("One"));

        await Started();

        Assert.Single(_push.Checks);
        Assert.Empty(_push.Subscribes);
        Assert.DoesNotContain("browser-subscribe", _log);
        Assert.DoesNotContain("browser-unsubscribe", _log);
    }

    [Fact]
    public async Task SavingASwitchedOnChannel_AsksFromTheTap_AndRegisters()
    {
        _browser.Answer = "granted";
        Saved(Channel("One"));
        var service = await Started();
        _log.Clear();

        service.RequestPermissionFor(Channel("One", notify: true));
        await Switch("One", true);
        await service.IdleAsync();

        Assert.Equal("request", _log[0]);
        Assert.Equal(["One"], Sent());
        Assert.True(service.IsRegistered(_channels.Find("One")!));
    }

    [Fact]
    public async Task SavedOn_WithThePermissionDenied_NothingIsRegistered()
    {
        _browser.Answer = "denied";
        Saved(Channel("One"));
        var service = await Started();

        service.RequestPermissionFor(Channel("One", notify: true));
        await Switch("One", true);
        await service.IdleAsync();

        Assert.Equal("denied", service.Permission);
        Assert.Empty(_push.Subscribes);
        Assert.DoesNotContain("browser-subscribe", _log);
    }

    [Theory]
    [InlineData("default", Key, true, true)]
    [InlineData("default", Key, false, false)]  // saved switched off
    [InlineData("default", null, true, false)]  // no key
    [InlineData("default", Key2, true, false)]  // rejected
    [InlineData("granted", Key, true, false)]
    [InlineData("denied", Key, true, false)]
    public async Task SaveAsksForThePermission_OnlyWhenItIsNeeded(string permission, string? key, bool on, bool asks)
    {
        _browser.Env = new NotificationEnv(true, permission, "android");
        var service = await Started();
        var saving = Channel("One", notify: on, key: key); // not saved yet
        await service.CheckAsync(saving);

        service.RequestPermissionFor(saving);
        await service.IdleAsync();

        Assert.Equal(asks, _log.Contains("request"));
    }

    [Theory]
    [InlineData("default", null, false, true)]
    [InlineData("granted", Key, false, true)]    // the key is there, the switch is off
    [InlineData("granted", Key2, true, true)]    // another key
    [InlineData("granted", Key, true, false)]    // as offered
    [InlineData("denied", null, false, false)]
    public async Task AnInviteForAJoinedChannel_IsReviewedWhenItWouldChangeNotifications(string permission, string? savedKey, bool on, bool review)
    {
        _browser.Env = new NotificationEnv(true, permission, "android");
        var service = await Started();

        Assert.Equal(review, service.Offers(Channel("One"), Channel("One", notify: on, key: savedKey)));
        Assert.False(service.Offers(Channel("One", key: null), Channel("One", notify: on, key: savedKey)));
    }

    [Fact]
    public async Task TheLastSwitchOff_SendsTheEmptySet_ThenDropsTheSubscription()
    {
        _browser.Env = new NotificationEnv(true, "granted", "android");
        _browser.Answer = "granted";
        Saved(Channel("One", notify: true), Channel("Two", notify: true));
        var service = await Started();

        await Switch("One", false);
        await service.IdleAsync();
        Assert.Equal(["Two"], Sent());
        Assert.DoesNotContain("browser-unsubscribe", _log);

        _log.Clear();
        await Switch("Two", false);
        await service.IdleAsync();

        Assert.Empty(Sent());
        Assert.True(_log.IndexOf("subscribe:") < _log.IndexOf("browser-unsubscribe"));
        Assert.Null(_browser.Subscription);
        Assert.False(service.IsRegistered(_channels.Find("Two")!));

        // On again: a new subscription.
        await Switch("Two", true);
        await service.IdleAsync();
        Assert.Contains("browser-subscribe", _log);
        Assert.Equal(["Two"], Sent());
    }

    [Fact]
    public async Task TheLastSwitchOff_DropsTheSubscriptionEvenWhenTheServiceIsUnreachable()
    {
        _browser.Env = new NotificationEnv(true, "granted", "android");
        Saved(Channel("One", notify: true));
        var service = await Started();
        _push.Down = true;

        await Switch("One", false);
        await service.IdleAsync();

        Assert.Null(_browser.Subscription);
    }

    [Fact]
    public async Task ARemovedChannel_StopsAtOnce()
    {
        _browser.Env = new NotificationEnv(true, "granted", "android");
        Saved(Channel("One", notify: true), Channel("Two", notify: true));
        var service = await Started();

        await _channels.SaveAsync(_channels.Configs.Where(c => c.Name != "Two").ToList());
        await service.IdleAsync();

        Assert.Equal(["One"], Sent());
    }

    [Fact]
    public async Task ANewIdentity_RegistersAgain_ANewNameDoesNot()
    {
        _browser.Env = new NotificationEnv(true, "granted", "android");
        Saved(Channel("One", notify: true));
        var service = await Started();

        await _identity.UpdateNamesAsync("Another name", "AN");
        await service.IdleAsync();
        Assert.Single(_push.Subscribes);

        var identity = await _identity.RegenerateAsync();
        await service.IdleAsync();

        Assert.Equal(2, _push.Subscribes.Count);
        Assert.Equal(Convert.ToBase64String(identity.PublicKey), _push.Subscribes[^1].Key);
    }

    [Fact]
    public async Task TheBrowserSubscribe_IsGivenTheVapidKeyOnly()
    {
        object?[]? sent = null;
        var js = new Mock<IJSRuntime>();
        js.Setup(j => j.InvokeAsync<PushSubscriptionInfo?>("relayMessenger.notifications.subscribe",
                It.IsAny<CancellationToken>(), It.IsAny<object?[]?>()))
            .Callback((string _, CancellationToken _, object?[]? args) => sent = args)
            .Returns(ValueTask.FromResult<PushSubscriptionInfo?>(new("e", "p", "a")));

        var result = await new NotificationInterop(js.Object).SubscribeAsync("vapid");

        Assert.Equal(new PushSubscriptionInfo("e", "p", "a"), result);
        Assert.Equal(["vapid"], sent!);
    }

    [Fact]
    public async Task UnreachableThenRefresh_AndARejectedKey()
    {
        _browser.Env = new NotificationEnv(true, "granted", "android");
        _push.Down = true;
        Saved(Channel("One", notify: true), Channel("Two", key: Key2));

        var service = await Started();
        Assert.Equal(KeyCheck.Unreachable, service.CheckOf(Channel("One")));
        Assert.False(service.IsRegistered(Channel("One")));

        _push.Down = false;
        await service.RefreshAsync();
        await service.IdleAsync();

        Assert.Equal(KeyCheck.Accepted, service.CheckOf(Channel("One")));
        Assert.Equal(KeyCheck.Rejected, service.CheckOf(Channel("Two", key: Key2)));
        Assert.True(service.IsRegistered(Channel("One")));
    }

    [Fact]
    public async Task ATappedNotification_OpensOnlyAKnownChannel()
    {
        Saved(Channel("One"));
        var service = await Started();

        await _browser.Tap!("c:Nope");
        await service.OpenAsync("d:123");
        await service.OpenAsync("junk");
        Assert.Null(_nav.OpenThread);

        await _browser.Tap!("c:One");
        Assert.Equal(ConversationKey.ForChannel("One"), _nav.OpenThread);
    }

    private sealed class Storage(List<string> log) : IStorageInterop
    {
        public Dictionary<string, string> Items { get; } = [];
        public Task<string?> GetItemAsync(string key) => Task.FromResult(Items.GetValueOrDefault(key));
        public Task SetItemAsync(string key, string value)
        {
            log.Add("save:" + key);
            Items[key] = value;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeInterop(List<string> log) : INotificationInterop
    {
        public NotificationEnv Env { get; set; } = new(true, "default", "android");
        public string Answer { get; set; } = "default";
        public PushSubscriptionInfo? Subscription { get; private set; }
        public string? SubscribedWith { get; private set; }
        public Func<string, Task>? Tap { get; private set; }

        public Task<NotificationEnv> ReadAsync()
        {
            log.Add("read");
            return Task.FromResult(Env);
        }

        public Task<string> RequestPermissionAsync()
        {
            log.Add("request");
            Env = Env with { Permission = Answer };
            return Task.FromResult(Answer);
        }

        public Task<PushSubscriptionInfo?> SubscribeAsync(string vapidPublicKey)
        {
            log.Add("browser-subscribe");
            SubscribedWith = vapidPublicKey;
            Subscription ??= new PushSubscriptionInfo("https://fcm.googleapis.com/x", "p", "a");
            return Task.FromResult<PushSubscriptionInfo?>(Subscription);
        }

        public Task<PushSubscriptionInfo?> GetSubscriptionAsync() => Task.FromResult(Subscription);

        public Task UnsubscribeAsync()
        {
            log.Add("browser-unsubscribe");
            Subscription = null;
            return Task.CompletedTask;
        }

        public Task ListenAsync(Func<string, Task> onOpened)
        {
            log.Add("listen");
            Tap = onOpened;
            return Task.CompletedTask;
        }
    }
}
