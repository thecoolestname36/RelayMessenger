using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.History;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Services.Notifications;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Chat notifications over Relay Services: states, enabling, my own switch, registration, opening a tap.</summary>
public class NotificationServiceTests
{
    private readonly FakeRelayServices _services = new();
    private readonly FakeInterop _browser = new();
    private readonly Storage _storage = new();
    private readonly MeshIdentityService _identity;
    private readonly ChannelService _channels;
    private readonly AppNavigationState _nav = new();
    private readonly RelayHistoryService _history;
    private readonly HistorySync _sync;
    private readonly Dictionary<string, HistoryStatus> _statuses = new();
    private readonly Dictionary<string, PushChannelState> _pushStates = new();
    private readonly string _privatePsk = PushClientTests.PrivatePsk;

    public NotificationServiceTests()
    {
        _identity = new MeshIdentityService(_storage, NullLogger<MeshIdentityService>.Instance);
        _channels = new ChannelService(_storage, NullLogger<ChannelService>.Instance);
        _identity.GetAsync().GetAwaiter().GetResult();
        _services.IsReachable = true;
        var mqtt = new Mock<IMqttService>();
        mqtt.SetupGet(m => m.BrokerUrl).Returns("wss://relay.test/msh");
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        var router = new MessageRouterService(mqtt.Object, nodes, _identity, _channels, NullLogger<MessageRouterService>.Instance, new OutboundQueue(mqtt.Object, interval: TimeSpan.Zero));
        var conversations = new ConversationService(router, _channels, nodes);
        var choices = new HistoryChoiceService(_channels, _storage, mqtt.Object, _identity);
        _history = new RelayHistoryService(_services, mqtt.Object, _channels, _identity, _storage, NullLogger<RelayHistoryService>.Instance, choices);
        _sync = new HistorySync(mqtt.Object, _services, router.HandleReplayedAsync, _channels, conversations, choices, _identity, _storage, history: _history);

        _services.Handle = (method, route, body) => route switch
        {
            ServicesRoutes.HistoryStatus => (200, new HistoryStatusResponse(((HistoryStatusRequest)body!).Conversations.Select(c => _statuses.GetValueOrDefault(c) ?? new HistoryStatus(c, false, false)).ToArray()), null),
            ServicesRoutes.HistoryLeases when method == HttpMethod.Post => AddLease(((LeaseBody)body!).Conversation),
            ServicesRoutes.PushCheck or ServicesRoutes.PushSubscribe => (200, new PushStatesResponse(_pushStates.Values.ToArray(), []), null),
            ServicesRoutes.PushVapid => (200, new VapidResponse("vapid-key"), null),
            ServicesRoutes.PushLeases => (200, new PushLeaseStatus("x", true, true, false), null),
            ServicesRoutes.AccessRequests => (200, new AccessMeResponse("anonymous", new AccessRequestState("pending", "push", "x")), null),
            _ => (200, null, null),
        };
    }

    private (int, object?, string?) AddLease(string conversation)
    {
        var status = new HistoryStatus(conversation, true, false, true);
        _statuses[conversation] = status;
        return (200, status, null);
    }

    private NotificationService Service(bool url = true)
    {
        _services.IsAvailable = url;
        return new NotificationService(_services, new PushClient(_services), _browser, _channels, _identity, _nav, _sync, _history, _storage,
            NullLogger<NotificationService>.Instance);
    }

    private async Task<NotificationService> Started(params ChannelConfig[] channels)
    {
        if (channels.Length > 0) await _channels.SaveAsync(channels);
        var service = Service();
        await service.StartAsync();
        await service.IdleAsync();
        return service;
    }

    private static string Conv(ChannelConfig c) => PushClient.ConversationOf(c);
    private ChannelConfig PrivateChannel(bool notify = false) => new("Private", _privatePsk, Notify: notify);
    private string Dm(uint peer) => KeyedConversationId.Direct(_identity.Current!.NodeNum, peer).ToString();

    private async Task Keep(string conversation, bool mine = true)
    {
        _statuses[conversation] = new HistoryStatus(conversation, true, false, mine);
        _services.RaiseStatusChanged(conversation);
        for (var i = 0; i < 200 && !(_sync.Statuses.TryGetValue(conversation, out var s) && s.Stored); i++) await Task.Delay(10);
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
    public async Task AChannelWithNoEncryption_IsUnencrypted_WithNoKeyNotice()
    {
        var open = new ChannelConfig("Open", "AA==");
        var service = await Started(open);
        var state = service.GetState(Conv(open));
        Assert.Equal(ChatNotificationAvailability.Unencrypted, state.Availability);
        Assert.False(state.ShowsKeyNotice);
    }

    [Fact]
    public async Task Blocked_WhenThePermissionIsDenied()
    {
        _browser.Env = new NotificationEnv(true, "denied", "android");
        var service = await Started();
        Assert.Equal(ChatNotificationAvailability.Blocked, service.GetState(Dm(2)).Availability);
    }

    [Fact]
    public async Task AnUntrustedUser_NeedsTrust_ATrustedOneCanEnable()
    {
        var service = await Started();
        Assert.Equal(ChatNotificationAvailability.NeedsTrust, service.GetState(Dm(2)).Availability);
        _services.Access = ServicesAccess.Approved;
        Assert.Equal(ChatNotificationAvailability.CanEnable, service.GetState(Dm(2)).Availability);
    }

    [Fact]
    public async Task AChannelEnabledAfterWeRegistered_IsRegisteredAgain_Once()
    {
        _browser.Env = new NotificationEnv(true, "granted", "android");
        var channel = PrivateChannel(notify: true);
        _pushStates[channel.Name] = new PushChannelState(channel.Name, null, Enabled: false, TrustedOnly: false);
        var service = await Started(channel);
        var before = _services.To(ServicesRoutes.PushSubscribe).Count;
        Assert.True(before > 0);

        // Someone else enables it: only now can Services store it for us.
        _pushStates[channel.Name] = new PushChannelState(channel.Name, Conv(channel), Enabled: true, TrustedOnly: false);
        await Keep(Conv(channel), mine: false);
        await service.IdleAsync();
        Assert.Equal(before + 1, _services.To(ServicesRoutes.PushSubscribe).Count);

        await service.UpdateStateAsync(Conv(channel));
        await service.IdleAsync();
        Assert.Equal(before + 1, _services.To(ServicesRoutes.PushSubscribe).Count); // stored: nothing more to tell
    }

    [Fact]
    public async Task UpdateState_KnowsAnEnabledChannel_BeforeTheSyncSetHasIt()
    {
        var channel = PrivateChannel();
        var service = await Started(channel);
        _pushStates[channel.Name] = new PushChannelState(channel.Name, Conv(channel), Enabled: true, TrustedOnly: false);
        _statuses[Conv(channel)] = new HistoryStatus(Conv(channel), true, false);
        Assert.Equal(ChatNotificationAvailability.NeedsTrust, service.GetState(Conv(channel)).Availability);

        Assert.True(await service.UpdateStateAsync(Conv(channel)));
        Assert.Equal(ChatNotificationAvailability.Enabled, service.GetState(Conv(channel)).Availability);
    }

    [Fact]
    public async Task AskingTheAdmin_ShowsTheRequestAsPendingAtOnce()
    {
        var channel = PrivateChannel();
        var service = await Started(channel);
        _statuses[Conv(channel)] = new HistoryStatus(Conv(channel), false, false, false, AccessRequestStates.Pending);
        await service.AskAdminAsync(Conv(channel));
        Assert.Equal(AccessRequestStates.Pending, service.GetState(Conv(channel)).Request);
    }

    [Fact]
    public async Task OnlyAnApprovedUserOrAdmin_MayStopAChatForEveryone()
    {
        var channel = PrivateChannel();
        var service = await Started(channel);
        Assert.False(service.GetState(Conv(channel)).CanStopForEveryone);
        _services.Access = ServicesAccess.Approved;
        Assert.True(service.GetState(Conv(channel)).CanStopForEveryone);
        _services.Access = ServicesAccess.Admin;
        Assert.True(service.GetState(Conv(channel)).CanStopForEveryone);
    }

    [Fact]
    public async Task ADm_IsEnabled_WhenItsHistoryIsKept_AndMineIsMutedPerPeer()
    {
        var service = await Started();
        await Keep(Dm(2));
        var state = service.GetState(Dm(2));
        Assert.Equal(ChatNotificationAvailability.Enabled, state.Availability);
        Assert.True(state.HistoryKept);
        Assert.True(state.Mine);
        Assert.False(state.ShowsKeyNotice); // no key is uploaded for a DM

        await service.SetMineAsync(Dm(2), false);
        Assert.False(service.GetState(Dm(2)).Mine);
        Assert.True(service.GetState(Dm(3)).Mine);
        Assert.Contains("2", _storage.Items[NotificationService.MutedKey]);
        await service.SetMineAsync(Dm(2), true);
        Assert.True(service.GetState(Dm(2)).Mine);
    }

    [Fact]
    public async Task AChannel_IsEnabled_OnlyWithHistoryKeptAndAPushLease()
    {
        var channel = PrivateChannel();
        _pushStates[channel.Name] = new PushChannelState(channel.Name, Conv(channel), Enabled: false, TrustedOnly: false);
        var service = await Started(channel);
        _services.Access = ServicesAccess.Approved;
        await Keep(Conv(channel));
        Assert.Equal(ChatNotificationAvailability.CanEnable, service.GetState(Conv(channel)).Availability); // kept, but no key held

        _pushStates[channel.Name] = new PushChannelState(channel.Name, Conv(channel), Enabled: true, TrustedOnly: false);
        _services.RaiseAccessChanged();
        for (var i = 0; i < 200 && service.GetState(Conv(channel)).Availability != ChatNotificationAvailability.Enabled; i++) await Task.Delay(10);
        var state = service.GetState(Conv(channel));
        Assert.Equal(ChatNotificationAvailability.Enabled, state.Availability);
        Assert.True(state.ShowsKeyNotice); // an encrypted channel with its own key: the calm notice
    }

    [Fact]
    public async Task ATrustedOnlyChannel_ShowsItsReason_NotTheKeyNotice()
    {
        var channel = new ChannelConfig("Public", "AQ==");
        _pushStates[channel.Name] = new PushChannelState(channel.Name, Conv(channel), Enabled: false, TrustedOnly: true);
        var service = await Started(channel);
        var state = service.GetState(Conv(channel));
        Assert.True(state.TrustedOnly);
        Assert.False(state.ShowsKeyNotice);
        Assert.Equal(ChatNotificationAvailability.NeedsTrust, state.Availability);
    }

    [Fact]
    public async Task Enable_ADm_AddsTheHistoryLease_Only()
    {
        var service = await Started();
        _services.Access = ServicesAccess.Approved;
        var r = await service.EnableAsync(Dm(2));

        Assert.True(r.Ok);
        Assert.Equal(Dm(2), ((LeaseBody)_services.To(ServicesRoutes.HistoryLeases).Single().Body!).Conversation);
        Assert.Empty(_services.To(ServicesRoutes.PushLeases)); // a DM has no push lease and uploads no key
    }

    [Fact]
    public async Task Enable_AChannel_KeepsItsHistory_ThenUploadsTheSealedKey_AndSwitchesItOn()
    {
        var channel = PrivateChannel();
        var service = await Started(channel);
        _services.Access = ServicesAccess.Approved;

        var r = await service.EnableAsync(Conv(channel));

        Assert.True(r.Ok);
        var order = _services.Calls.Select(c => c.Route).Where(x => x is ServicesRoutes.HistoryLeases or ServicesRoutes.PushLeases).ToList();
        Assert.Equal([ServicesRoutes.HistoryLeases, ServicesRoutes.PushLeases], order);
        var upload = (PushLeaseBody)_services.To(ServicesRoutes.PushLeases).Single().Body!;
        Assert.DoesNotContain(_privatePsk, upload.SealedPsk);
        Assert.True(_channels.Find("Private")!.Notify);
    }

    [Fact]
    public async Task Enable_AChannel_AlreadyKept_AddsNoSecondHistoryLease()
    {
        var channel = PrivateChannel();
        var service = await Started(channel);
        _services.Access = ServicesAccess.Approved;
        await Keep(Conv(channel), mine: false); // someone else keeps it
        await service.EnableAsync(Conv(channel));
        Assert.Empty(_services.To(ServicesRoutes.HistoryLeases));
        Assert.Single(_services.To(ServicesRoutes.PushLeases));
    }

    [Fact]
    public async Task Enable_AChannelWithNoKey_IsRefused_AndNothingIsSent()
    {
        var open = new ChannelConfig("Open", "AA==");
        var service = await Started(open);
        var r = await service.EnableAsync(Conv(open));
        Assert.Equal(ServicesErrors.Keyless, r.Code);
        Assert.Empty(_services.To(ServicesRoutes.HistoryLeases));
        Assert.Empty(_services.To(ServicesRoutes.PushLeases));
    }

    [Fact]
    public async Task Enable_NameTaken_IsReturnedAsTheCode()
    {
        var channel = PrivateChannel();
        var service = await Started(channel);
        var inner = _services.Handle;
        _services.Handle = (m, r, b) => r == ServicesRoutes.HistoryLeases ? (409, null, ServicesErrors.NameTaken) : inner(m, r, b);
        var r = await service.EnableAsync(Conv(channel));
        Assert.Equal(ServicesErrors.NameTaken, r.Code);
        Assert.False(_channels.Find("Private")!.Notify);
    }

    [Fact]
    public async Task DisableForEveryone_DeletesThePushLease_OfAChannel()
    {
        var channel = PrivateChannel();
        var service = await Started(channel);
        await service.DisableForEveryoneAsync(Conv(channel));
        var call = _services.Calls.Last(c => c.Method == HttpMethod.Delete);
        Assert.Equal(ServicesRoutes.WithConversation(ServicesRoutes.PushLease, Conv(channel)), call.Route);
    }

    [Fact]
    public async Task MyChannelSwitch_IsTheChannelsNotifyFlag()
    {
        var channel = PrivateChannel(notify: true);
        var service = await Started(channel);
        Assert.True(service.GetState(Conv(channel)).Mine);
        await service.SetMineAsync(Conv(channel), false);
        Assert.False(_channels.Find("Private")!.Notify);
    }

    [Fact]
    public async Task AskAdmin_FilesTheRequest_RequestsThePermission_AndRemembersTheChat()
    {
        var channel = PrivateChannel();
        var service = await Started(channel);

        var r = await service.AskAdminAsync(Conv(channel));

        Assert.True(r.Ok);
        var body = (AccessRequestBody)_services.To(ServicesRoutes.AccessRequests).Single().Body!;
        Assert.Equal((ServicesModules.Push, Conv(channel)), (body.Module, body.Subject));
        Assert.Contains("request", _browser.Log);
        Assert.Contains(Conv(channel), _storage.Items[NotificationService.AskedAdminKey]);
    }

    [Fact]
    public async Task AfterApproval_TheAskedChatIsEnabled_WithNoFurtherTap()
    {
        var channel = PrivateChannel();
        var service = await Started(channel);
        await service.AskAdminAsync(Conv(channel));

        _services.Access = ServicesAccess.Approved;
        _services.RaiseAccessChanged();

        for (var i = 0; i < 300 && _services.To(ServicesRoutes.PushLeases).Count == 0; i++) await Task.Delay(10);
        Assert.Single(_services.To(ServicesRoutes.PushLeases));
        Assert.Single(_services.To(ServicesRoutes.HistoryLeases));
    }

    [Fact]
    public async Task AnApproval_ThatComesAsTheConnectionGoes_EnablesTheAskedChatOnceItIsBack()
    {
        var channel = PrivateChannel();
        var service = await Started(channel);
        await service.AskAdminAsync(Conv(channel));
        var answer = _services.Handle;
        _services.Handle = (_, _, _) => (0, null, null);
        _services.Access = ServicesAccess.Approved;
        _services.RaiseAccessChanged();
        await service.IdleAsync();
        Assert.Empty(_services.To(ServicesRoutes.PushLeases));

        _services.Handle = answer;
        _services.RaiseReconnected();
        for (var i = 0; i < 300 && _services.To(ServicesRoutes.PushLeases).Count == 0; i++) await Task.Delay(10);
        Assert.Single(_services.To(ServicesRoutes.PushLeases));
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
        Assert.Equal(["Private"], last.Channels.Select(c => c.Name));
        Assert.Equal([5u], last.MutedDirects!);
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
}
