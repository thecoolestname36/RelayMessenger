using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Services.Notifications;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Chat notifications over Relay Services: states, asking, my own switch, registration, the service worker's list, opening a tap.</summary>
public class NotificationServiceTests
{
    private readonly FakeRelayServices _services = new();
    private readonly FakeInterop _browser = new();
    private readonly FakeDirectory _directory = new();
    private readonly Storage _storage = new();
    private readonly MeshIdentityService _identity;
    private readonly ChannelService _channels;
    private readonly NodeService _nodes = new(NullLogger<NodeService>.Instance);
    private readonly ConversationIds _ids;
    private readonly AppNavigationState _nav = new();
    private readonly ApprovalsClient _approvals;
    private readonly HistoryChoiceService _choices;
    private readonly Dictionary<(string What, string Id), string> _states = new();
    private readonly string _privatePsk = PushClientTests.PrivatePsk;

    public NotificationServiceTests()
    {
        _identity = new MeshIdentityService(_storage, NullLogger<MeshIdentityService>.Instance);
        _channels = new ChannelService(_storage, NullLogger<ChannelService>.Instance);
        _identity.GetAsync().GetAwaiter().GetResult();
        _services.IsReachable = true;
        _ids = new ConversationIds(_channels, _identity, _nodes, new ChannelKeyring());
        _choices = new HistoryChoiceService(_channels, _storage, new Mock<IMqttService>().Object, _identity);

        _services.Handle = (method, route, body) => route switch
        {
            ServicesRoutes.ApprovalStatus => (200, Statuses((ApprovalStatusRequest)body!), null),
            ServicesRoutes.ApprovalRequests => Ask((ApprovalRequestBody)body!),
            ServicesRoutes.PushSubscribe => (200, new PushStatesResponse([], []), null),
            ServicesRoutes.PushVapid => (200, new VapidResponse("vapid-key"), null),
            _ => (200, null, null),
        };
        _approvals = new ApprovalsClient(_services, _identity, _channels, _ids, _storage);
    }

    private ApprovalStatusResponse Statuses(ApprovalStatusRequest asked)
    {
        lock (_states) return new(asked.Conversations.Select(c => new ApprovalStatus(c.Id, _states.GetValueOrDefault((asked.What, c.Id), ApprovalStates.None))).ToArray());
    }

    // An admin's own request is approved at once; anybody else's waits.
    private (int, object?, string?) Ask(ApprovalRequestBody body)
    {
        var id = body.Conversations[0].Id;
        var state = _services.Access == ServicesAccess.Admin ? ApprovalStates.Approved : ApprovalStates.Pending;
        lock (_states) _states[(body.What, id)] = state;
        return (200, new ApprovalStatus(id, state, ByMe: state == ApprovalStates.Pending), null);
    }

    private NotificationService Service(bool url = true)
    {
        _services.IsAvailable = url;
        return new NotificationService(_services, new PushClient(_services, _ids), _browser, _channels, _identity, _ids, _nav, _approvals, _choices,
            _directory, _storage, NullLogger<NotificationService>.Instance);
    }

    private async Task<NotificationService> Started(params ChannelConfig[] channels)
    {
        if (channels.Length > 0) await _channels.SaveAsync(channels);
        var service = Service();
        await service.StartAsync();
        await Idle(service);
        return service;
    }

    private async Task Idle(NotificationService service)
    {
        await _approvals.IdleAsync();
        await service.IdleAsync();
    }

    private static string Conv(ChannelConfig c) => TestIds.DirectSide(c.Name, c.Psk);
    private ChannelConfig PrivateChannel(bool notify = false) => new("Private", _privatePsk, Notify: notify);

    /// <summary>The DM with identity <paramref name="peer"/> (a seed): its public key is learned first, as a NodeInfo would, so it has an id.</summary>
    private string Dm(byte peer)
    {
        TestIds.Learn(_nodes, peer);
        return KeyedConversationId.Direct(_identity.Current!.PublicKey, TestIds.Identity(peer).PublicKey).ToString();
    }

    private static string KeyHex(byte seed) => Convert.ToHexStringLower(TestIds.Identity(seed).PublicKey);

    // An admin answers: the server says so and the hub tells.
    private async Task Answer(NotificationService service, string what, string conversation, string state)
    {
        lock (_states) _states[(what, conversation)] = state;
        _services.RaiseApprovalChanged(new ApprovalNews(what, conversation, state));
        await Idle(service);
    }

    [Fact]
    public async Task WithoutAUrl_EverythingIsHidden()
    {
        var service = Service(url: false);
        await service.StartAsync();
        Assert.False(service.IsAvailable);
        Assert.Equal(ChatNotificationAvailability.Hidden, service.GetState(Dm(2)).Availability);
        Assert.Empty(_browser.Log);
    }

    [Fact]
    public async Task AnApproval_IsToldToTheViews()
    {
        var channel = PrivateChannel(notify: true);
        var service = await Started(channel);
        var seen = new List<ChatNotificationAvailability>();
        service.OnChanged += () => { lock (seen) seen.Add(service.GetState(Conv(channel)).Availability); };

        await Answer(service, ApprovalKinds.Notifications, Conv(channel), ApprovalStates.Approved);

        lock (seen) Assert.Equal(ChatNotificationAvailability.Enabled, seen[^1]);
    }

    [Fact]
    public async Task ABrowserWithoutPush_IsNotAvailable()
    {
        _browser.Env = new NotificationEnv(false, "default", "desktop");
        var service = await Started();
        Assert.False(service.IsAvailable);
        Assert.Equal(ChatNotificationAvailability.Hidden, service.GetState(Dm(2)).Availability);
    }

    [Fact]
    public async Task Offline_WhenServicesAreConfiguredButUnreachable()
    {
        var service = await Started();
        _services.IsReachable = false;
        Assert.Equal(ChatNotificationAvailability.Offline, service.GetState(Dm(2)).Availability);
    }

    [Fact]
    public async Task Blocked_WhenThePermissionIsDenied()
    {
        _browser.Env = new NotificationEnv(true, "denied", "android");
        var service = await Started();
        Assert.Equal(ChatNotificationAvailability.Blocked, service.GetState(Dm(2)).Availability);
    }

    [Theory]
    [InlineData("AQ==")] // a public key
    [InlineData("")]     // none
    [InlineData("AAECAwQFBgcICQoLDA0ODw==")]
    public async Task EveryChannel_IsApprovedAndSwitchedAsAnyOther(string psk)
    {
        var channel = new ChannelConfig("Any", psk);
        var service = await Started(channel);
        Assert.Equal(ChatNotificationAvailability.NeedsApproval, service.GetState(Conv(channel)).Availability);

        await Answer(service, ApprovalKinds.Notifications, Conv(channel), ApprovalStates.Approved);
        Assert.Equal(new ChatNotificationState(ChatNotificationAvailability.Enabled, false, ApprovalState.Approved), service.GetState(Conv(channel)));
        await service.SetMineAsync(Conv(channel), true);
        Assert.True(service.GetState(Conv(channel)).Mine);
    }

    [Fact]
    public async Task AChatThatIsOn_NeedsThePermission_UntilTheBrowserWasAsked()
    {
        var channel = PrivateChannel(notify: true);
        var service = await Started(channel);
        Assert.False(service.GetState(Conv(channel)).NeedsPermission); // not approved yet: that comes first
        await Answer(service, ApprovalKinds.Notifications, Conv(channel), ApprovalStates.Approved);
        Assert.True(service.GetState(Conv(channel)).NeedsPermission);

        await service.SetMineAsync(Conv(channel), false);
        Assert.False(service.GetState(Conv(channel)).NeedsPermission);
        await service.SetMineAsync(Conv(channel), true);

        _browser.Answer = "granted";
        await service.RequestPermissionAsync();
        Assert.False(service.GetState(Conv(channel)).NeedsPermission);
    }

    [Fact]
    public async Task ADm_IsMutedPerPeer()
    {
        var service = await Started();
        var dm = Dm(2);
        await Answer(service, ApprovalKinds.Notifications, dm, ApprovalStates.Approved);
        service.GetState(dm);
        await Idle(service);
        var state = service.GetState(dm);
        Assert.Equal(ChatNotificationAvailability.Enabled, state.Availability);
        Assert.True(state.Mine);

        await service.SetMineAsync(dm, false);
        Assert.False(service.GetState(dm).Mine);
        Assert.True(service.GetState(Dm(3)).Mine);
        Assert.Equal([KeyHex(2)], JsonSerializer.Deserialize<string[]>(_storage.Items[NotificationService.MutedKey])!); // the other person's public key, no node number
        await service.SetMineAsync(dm, true);
        Assert.True(service.GetState(dm).Mine);
    }

    [Fact]
    public async Task AskAdmin_FilesTheRequest_RequestsThePermission_AndSwitchesMineOn()
    {
        var channel = PrivateChannel();
        var service = await Started(channel);

        Assert.Null(await service.AskAdminAsync(Conv(channel)));
        await Idle(service);

        var body = (ApprovalRequestBody)_services.To(ServicesRoutes.ApprovalRequests).Single().Body!;
        Assert.Equal(ApprovalKinds.Notifications, body.What);
        Assert.Equal([Conv(channel)], body.Conversations.Select(c => c.Id));
        Assert.NotNull(body.Conversations[0].Proof);
        Assert.Contains("request", _browser.Log);
        Assert.True(_channels.Find("Private")!.Notify); // so an approval registers with no further tap
        Assert.Equal(ApprovalState.Pending, service.GetState(Conv(channel)).Approval);
    }

    [Fact]
    public async Task ARefusedAsk_SaysWhy_AndSwitchesNothingOn()
    {
        var channel = PrivateChannel();
        var service = await Started(channel);
        var inner = _services.Handle;
        _services.Handle = (m, r, b) => r == ServicesRoutes.ApprovalRequests ? (429, null, ServicesErrors.Busy) : inner(m, r, b);

        Assert.Contains("Too many requests", await service.AskAdminAsync(Conv(channel)));
        Assert.False(_channels.Find("Private")!.Notify);
    }

    [Fact]
    public async Task TurningNotificationsOn_KeepsNoHistory()
    {
        _browser.Env = new NotificationEnv(true, "granted", "android");
        _services.Access = ServicesAccess.Admin;
        var channel = PrivateChannel();
        var service = await Started(channel);

        await service.AskAdminAsync(Conv(channel));
        await service.SetMineAsync(Conv(channel), true);
        var dm = Dm(2);
        await service.AskAdminAsync(dm);
        await Idle(service);

        Assert.All(_services.To(ServicesRoutes.ApprovalRequests), c => Assert.Equal(ApprovalKinds.Notifications, ((ApprovalRequestBody)c.Body!).What));
        Assert.DoesNotContain(_services.Calls, c => c.Route.Contains("/history/"));
        Assert.Equal(ChatNotificationAvailability.Enabled, service.GetState(Conv(channel)).Availability); // and it works without history
    }

    [Fact]
    public async Task TheNotificationsWords_FollowTheDevice()
    {
        // The service worker says "New message" for a chat listed as loading its history here, "New activity" for any other.
        var channel = PrivateChannel();
        var service = await Started(channel);
        var key = "ch:" + Conv(channel)[3..];
        Assert.Equal(new ChatEntry(key, "Private", false), _directory.Chats.Single());

        await Answer(service, ApprovalKinds.History, Conv(channel), ApprovalStates.Approved);
        Assert.Equal(new ChatEntry(key, "Private", true), _directory.Chats.Single());

        await _choices.SetLoadAsync(ConversationKey.ForChannel("Private"), false);
        await Idle(service);
        Assert.Equal(new ChatEntry(key, "Private", false), _directory.Chats.Single());

        var dm = Dm(2);
        await Answer(service, ApprovalKinds.History, dm, ApprovalStates.Approved);
        var node = TestIds.Identity(2).NodeNum;
        Assert.Contains(new ChatEntry($"dm:{node}", null, true), _directory.Chats);
        await _choices.SetLoadAsync(ConversationKey.ForDirect(node), false);
        await Idle(service);
        Assert.DoesNotContain(_directory.Chats, c => c.Key.StartsWith("dm:")); // not listed: the device does not load it

        var worker = File.ReadAllText(Path.Combine(ClientDirectory(), "wwwroot", "service-worker.js"));
        Assert.Contains("body: chat && chat.loads ? 'New message' : 'New activity'", worker);
    }

    private static string ClientDirectory()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(d!.FullName, "RelayMessenger.Client"))) d = d.Parent;
        return Path.Combine(d.FullName, "RelayMessenger.Client");
    }

    /// <summary>A server whose Push module is off has no such routes: nothing about notifications is offered, and nothing is asked again and again.</summary>
    [Fact]
    public async Task AServerWithoutPush_IsNotOffered()
    {
        _browser.Env = new NotificationEnv(true, "granted", "android");
        var inner = _services.Handle;
        _services.Handle = (m, r, b) => r.Contains("/push/") ? (404, null, null) : inner(m, r, b);
        var service = await Started(PrivateChannel(notify: true));

        Assert.False(service.IsOffered);
        Assert.False(service.IsAvailable);
        Assert.Null(service.Problem);
        Assert.Equal(ChatNotificationAvailability.Hidden, service.GetState(Dm(2)).Availability);
        Assert.Empty(_services.To(ServicesRoutes.PushSubscribe));

        _services.Handle = inner; // set up since: known at the next reconnect
        _services.RaiseReconnected();
        await Idle(service);
        Assert.True(service.IsAvailable);
        Assert.NotEmpty(_services.To(ServicesRoutes.PushSubscribe));
    }

    [Fact]
    public async Task ARegistrationTheServerCannotTake_IsShown_AndTriedAgain()
    {
        _browser.Env = new NotificationEnv(true, "granted", "android");
        var failures = 2;
        var inner = _services.Handle;
        _services.Handle = (m, r, b) => r == ServicesRoutes.PushSubscribe && failures-- > 0 ? (503, null, ServicesErrors.Busy) : inner(m, r, b);
        await _channels.SaveAsync([PrivateChannel(notify: true)]);
        var service = Service();
        var waits = new List<int>();
        service.RetryDelay = n => { lock (waits) waits.Add(n); return TimeSpan.FromMilliseconds(30); };
        var problems = new List<string?>();
        service.OnChanged += () => { lock (problems) problems.Add(service.Problem); };

        await service.StartAsync();
        for (var i = 0; i < 200 && (service.Problem is not null || _services.To(ServicesRoutes.PushSubscribe).Count < 3); i++) await Task.Delay(10);

        lock (problems) Assert.Contains(NotificationText.NotRegistered, problems);
        Assert.Null(service.Problem);
        lock (waits) Assert.Equal([1, 2], waits);
        await Task.Delay(80);
        Assert.Equal(3, _services.To(ServicesRoutes.PushSubscribe).Count);
    }

    [Fact]
    public async Task WithPermission_TheBrowserIsRegistered_ForAllDirects_AndTheSwitchedOnChannels()
    {
        _browser.Env = new NotificationEnv(true, "granted", "android");
        var on = PrivateChannel(notify: true);
        var off = new ChannelConfig("Quiet", Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray()));
        var service = await Started(on, off);
        await service.SetMineAsync(Dm(5), false);
        await service.IdleAsync();

        var last = (PushRegistration)_services.To(ServicesRoutes.PushSubscribe).Last().Body!;
        Assert.True(last.AllDirects);
        Assert.Equal([Conv(on)], last.Channels.Select(c => c.Id)); // the Direct side: no name is told
        Assert.Equal([KeyHex(5)], last.MutedDirects!);
    }

    [Fact]
    public async Task WithoutPermission_NothingIsRegistered_UntilItIsGranted()
    {
        var service = await Started(PrivateChannel(notify: true));
        Assert.Empty(_services.To(ServicesRoutes.PushSubscribe));
        _browser.Answer = "granted";
        await service.RequestPermissionAsync();
        await service.IdleAsync();
        Assert.NotEmpty(_services.To(ServicesRoutes.PushSubscribe));
    }

    [Fact]
    public async Task TheDeviceSwitch_TurnsEverythingOff_AndOnAgain()
    {
        _browser.Env = new NotificationEnv(true, "granted", "android");
        var service = await Started();
        await service.IdleAsync();
        Assert.NotEmpty(_services.To(ServicesRoutes.PushSubscribe));
        Assert.True(service.DeviceEnabled);

        await service.SetDeviceEnabledAsync(false);
        await service.IdleAsync();
        Assert.False(service.DeviceEnabled);
        Assert.Single(_services.To(ServicesRoutes.PushUnsubscribe));
        Assert.Contains("browser-unsubscribe", _browser.Log);
        Assert.Equal("1", _storage.Items[NotificationService.DeviceOffKey]);

        var before = _services.To(ServicesRoutes.PushSubscribe).Count;
        await service.SetDeviceEnabledAsync(true);
        await service.IdleAsync();
        Assert.True(_services.To(ServicesRoutes.PushSubscribe).Count > before);
    }

    [Fact]
    public async Task ATappedChannelNotification_OpensItsThread()
    {
        await Started(new ChannelConfig("One", "AQ=="));
        await _browser.Tap!("c:One");
        Assert.Equal(ConversationKey.ForChannel("One"), _nav.OpenThread);
    }

    [Fact]
    public async Task ATappedDirectNotification_OpensTheDmThread()
    {
        await Started();
        await _browser.Tap!("d:305419896");
        Assert.Equal(ConversationKey.ForDirect(305419896), _nav.OpenThread);
    }

    [Fact]
    public async Task AnUnknownChannelOrId_IsIgnored()
    {
        await Started();
        await _browser.Tap!("c:Nope");
        await _browser.Tap!("x:1");
        Assert.Null(_nav.OpenThread);
    }

    [Fact]
    public async Task ReadingAThread_ClosesItsNotifications_ByTheIdTheWorkerGaveThem()
    {
        var service = Service();
        await service.CloseShownAsync(ConversationKey.ForDirect(305419896));
        await service.CloseShownAsync(ConversationKey.ForChannel("One"));
        Assert.Equal(["close d:305419896", "close c:One"], _browser.Log);
    }

    [Fact]
    public async Task BackToTheFront_WithAThreadOpen_ClosesItsNotifications_AlsoWithoutServices()
    {
        var service = Service(url: false);
        _nav.OpenConversation(ConversationKey.ForDirect(7));
        await service.RefreshAsync();
        Assert.Equal(["close d:7"], _browser.Log);
    }

    [Fact]
    public async Task BackToTheFront_OnAnotherTab_ClosesNothing_TheThreadIsNotOnScreen()
    {
        var service = Service(url: false);
        _nav.OpenConversation(ConversationKey.ForDirect(7));
        _nav.Navigate(AppView.Map);
        await service.RefreshAsync();
        await service.StartAsync();
        Assert.Empty(_browser.Log);
    }

    [Fact]
    public async Task BackToTheFront_OnTheMapWithTheChatDocked_ClosesTheThreadItShows()
    {
        var service = Service(url: false);
        _nav.OpenConversation(ConversationKey.ForDirect(7));
        _nav.SetMapChatDocked(true);
        _nav.Navigate(AppView.Map);
        await service.RefreshAsync();
        Assert.Equal(["close d:7"], _browser.Log);
    }

    private sealed class Storage : IStorageInterop
    {
        public Dictionary<string, string> Items { get; } = [];
        public Task<string?> GetItemAsync(string key) => Task.FromResult(Items.GetValueOrDefault(key));
        public Task SetItemAsync(string key, string value) { Items[key] = value; return Task.CompletedTask; }
    }

    private sealed class FakeInterop : INotificationInterop
    {
        public List<string> Log { get; } = [];
        public NotificationEnv Env { get; set; } = new(true, "default", "android");
        public string Answer { get; set; } = "default";
        public PushSubscriptionInfo? Subscription { get; private set; }
        public Func<string, Task>? Tap { get; private set; }

        public Task<NotificationEnv> ReadAsync() => Task.FromResult(Env);

        public Task<string> RequestPermissionAsync()
        {
            Log.Add("request");
            Env = Env with { Permission = Answer };
            return Task.FromResult(Answer);
        }

        public Task<PushSubscriptionInfo?> SubscribeAsync(string vapidPublicKey)
        {
            Subscription ??= new PushSubscriptionInfo("https://fcm.googleapis.com/x", "p", "a");
            return Task.FromResult<PushSubscriptionInfo?>(Subscription);
        }

        public Task<PushSubscriptionInfo?> GetSubscriptionAsync() => Task.FromResult(Subscription);

        public Task UnsubscribeAsync()
        {
            Log.Add("browser-unsubscribe");
            Subscription = null;
            return Task.CompletedTask;
        }

        public Task ListenAsync(Func<string, Task> onOpened) { Tap = onOpened; return Task.CompletedTask; }

        public Task CloseShownAsync(string conversation) { Log.Add("close " + conversation); return Task.CompletedTask; }
    }

    private sealed class FakeDirectory : IChatDirectory
    {
        public IReadOnlyList<ChatEntry> Chats { get; private set; } = [];
        public Task SaveAsync(IReadOnlyList<ChatEntry> chats) { Chats = chats; return Task.CompletedTask; }
    }
}
