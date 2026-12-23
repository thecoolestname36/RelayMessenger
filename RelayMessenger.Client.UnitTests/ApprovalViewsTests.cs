using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Options;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.History;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Services.Notifications;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Client.Shared;
using RelayMessenger.Client.Views;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The Connection page's Approvals, and the history and notification rows of a conversation, rendered for real (no browser).</summary>
public class ApprovalViewsTests : IDisposable
{
    private readonly FakeRelayServices _services = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly Mock<IMqttService> _mqtt = new();
    private readonly Mock<IChatNotifications> _notifications = new();
    private ServiceProvider _provider = null!;
    private ApprovalsClient _approvals = null!;
    private HistorySync _sync = null!;

    private static readonly string Psk = Convert.ToBase64String(Enumerable.Repeat((byte)5, 32).ToArray());
    private static readonly string Direct = TestIds.DirectSide("Hikers", Psk);
    private ApprovalsOverview _overview = new([], []);
    private string? _askedFor; // the service there is a request for

    // Called by each test once the fake is set: without an address the services hold on to nothing.
    private void Build()
    {
        var identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        identity.GetAsync().GetAwaiter().GetResult();
        var channels = new ChannelService(_storage.Object, NullLogger<ChannelService>.Instance);
        channels.EnsureLoadedAsync().GetAwaiter().GetResult();
        channels.SaveAsync([new ChannelConfig("Hikers", Psk)]).GetAwaiter().GetResult();
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        var ids = new ConversationIds(channels, identity, nodes, new ChannelKeyring());
        _mqtt.SetupGet(m => m.BrokerUrl).Returns("wss://relay.test/msh");
        _mqtt.SetupGet(m => m.Region).Returns("US");
        var router = new MessageRouterService(_mqtt.Object, nodes, identity, channels, NullLogger<MessageRouterService>.Instance, new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero));
        var choices = new HistoryChoiceService(channels, _storage.Object, _mqtt.Object, identity);
        _approvals = new ApprovalsClient(_services, identity, channels, ids, _storage.Object);
        _sync = new HistorySync(_mqtt.Object, _services, (_, _, _, _) => Task.CompletedTask, channels, new ConversationService(router, channels, nodes), choices, identity, ids, _storage.Object, _approvals);
        _notifications.SetupGet(n => n.IsAvailable).Returns(true);
        _notifications.SetupGet(n => n.IsOffered).Returns(true);
        _notifications.SetupGet(n => n.Permission).Returns("granted");
        _notifications.Setup(n => n.GetState(It.IsAny<string>())).Returns(new ChatNotificationState(ChatNotificationAvailability.NeedsApproval, false, ApprovalState.None));
        _services.Handle = (_, route, body) => route switch
        {
            ServicesRoutes.ApprovalStatus => (200, new ApprovalStatusResponse(((ApprovalStatusRequest)body!).Conversations.Select(c => Status(c.Id, ((ApprovalStatusRequest)body).What)).ToArray()), null),
            ServicesRoutes.ApprovalRequests => (200, Status(Direct, _askedFor = ((ApprovalRequestBody)body!).What), null),
            ServicesRoutes.ApprovalsAdmin => (200, _overview, null),
            _ => (404, null, null),
        };

        _provider = new ServiceCollection()
            .AddSingleton<IRelayServicesClient>(_services)
            .AddSingleton(_mqtt.Object)
            .AddSingleton(_notifications.Object)
            .AddSingleton(router)
            .AddSingleton(identity)
            .AddSingleton(channels)
            .AddSingleton(nodes)
            .AddSingleton(ids)
            .AddSingleton(_approvals)
            .AddSingleton(_sync)
            .AddSingleton(new RelayHistoryService(choices))
            .AddSingleton(new AppNavigationState())
            .AddSingleton(Mock.Of<IJSRuntime>())
            .AddSingleton(Microsoft.Extensions.Options.Options.Create(new MqttOptions()))
            .BuildServiceProvider();
    }

    private ApprovalStatus Status(string id, string what) => what == _askedFor ? new(id, ApprovalStates.Pending, ByMe: true) : new(id, ApprovalStates.None);

    public void Dispose()
    {
        _sync.Dispose();
        _provider.Dispose();
    }

    private async Task<string> RenderAsync<T>(Dictionary<string, object?>? parameters = null) where T : IComponent
    {
        await _approvals.IdleAsync();
        await using var renderer = new HtmlRenderer(_provider, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<T>(parameters is null ? ParameterView.Empty : ParameterView.FromDictionary(parameters));
            await _approvals.IdleAsync();
            await Task.Yield(); // what was loaded meanwhile is drawn
            return root.ToHtmlString();
        });
    }

    private Task<string> History() => RenderAsync<HistoryControls>(new() { ["Key"] = ConversationKey.ForChannel("Hikers") });
    private Task<string> Notifications() => RenderAsync<NotificationRow>(new() { ["Conversation"] = Direct });

    [Fact]
    public async Task WithoutRelayServices_NothingAboutApprovalShows()
    {
        _services.IsAvailable = false;
        Build();
        _notifications.SetupGet(n => n.IsAvailable).Returns(false);

        var connection = await RenderAsync<ConnectionView>();

        Assert.Contains("Relay Broker", connection);
        Assert.DoesNotContain("Approvals", connection);
        Assert.DoesNotContain("data-testid=\"approvals\"", connection);
        Assert.DoesNotContain("Ask the admin", connection);
        Assert.Empty((await History()).Trim());
        Assert.Empty((await Notifications()).Trim());
        Assert.Empty(_services.Calls);
    }

    [Fact]
    public async Task AUser_SeesWhatTheyAskedFor_AndAsksInAConversationsSettings()
    {
        Build();
        await _approvals.RefreshAsync();
        var history = await History();
        Assert.Contains("data-testid=\"history-ask\"", history);
        Assert.Contains("Ask the admin", history);
        Assert.Contains("data-testid=\"notify-action\"", await Notifications());

        await _approvals.AskAsync(ApprovalKinds.History, ConversationKey.ForChannel("Hikers"));
        var connection = await RenderAsync<ConnectionView>();

        Assert.Contains("Approvals", connection);
        Assert.Contains("What needs approval", connection);
        Assert.Contains("data-testid=\"my-request\"", connection);
        Assert.Contains("History for Hikers", connection);
        Assert.Contains("data-testid=\"my-request-cancel\"", connection);
        Assert.DoesNotContain("data-testid=\"admin-approvals\"", connection);
        Assert.Contains("data-testid=\"history-cancel\"", await History());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAdmin_SeesTheInbox_AndWhetherTheRelayAsks(bool relayAsks)
    {
        _services.Access = ServicesAccess.Admin;
        Build();
        _mqtt.SetupGet(m => m.BroadcastNeedsApproval).Returns(relayAsks);
        var asker = Convert.ToBase64String(TestIds.Identity(3).PublicKey);
        _overview = new(
            [new PendingApproval(ApprovalKinds.Broadcast, [Direct, TestIds.Channel("Hikers", Psk)], asker, "!00000001", "Ann", 5, false, Number: 2),
             new PendingApproval(ApprovalKinds.History, [TestIds.DirectSide("Other", Psk)], asker, "!00000001", "Ann", 6, false)],
            [new ApprovalDecision(ApprovalKinds.Notifications, [Direct], true, "!00000002", 7, false),
             new ApprovalDecision(ApprovalKinds.History, [Direct], false, "!00000002", 8, false)]);

        await _approvals.RefreshAsync();
        var html = await RenderAsync<ConnectionView>();

        Assert.Contains("data-testid=\"admin-approvals\"", html);
        Assert.Equal(!relayAsks, html.Contains("data-testid=\"approvals-not-asked\""));
        Assert.Contains("Broadcast for Hikers, number 2", html);
        Assert.Contains("the server does not know its name", html);
        Assert.Contains("data-testid=\"approval-approve\"", html);
        Assert.Contains("data-testid=\"approval-deny\"", html);
        Assert.Contains("data-testid=\"pre-approve\"", html);
        Assert.Contains("data-testid=\"take-back\"", html);
        Assert.Contains("data-testid=\"approve-refused\"", html);
        Assert.Contains("Approve", await History()); // where a user sees "Ask the admin"
    }

    /// <summary>Whoever is in two channels can put them into one request. An admin whose app can tell is not offered to approve it.</summary>
    [Fact]
    public async Task TwoChannelsInOneRequest_AreSaid_AndCannotBeApprovedThere()
    {
        _services.Access = ServicesAccess.Admin;
        Build();
        var asker = Convert.ToBase64String(TestIds.Identity(3).PublicKey);
        var (foreign, onAir) = (TestIds.DirectSide("Mallory", Psk), TestIds.Channel("LongFast", "AQ=="));
        _overview = new([new PendingApproval(ApprovalKinds.History, [foreign, onAir], asker, "!00000001", "Mal", 5, true)],
            [new ApprovalDecision(ApprovalKinds.History, [foreign, onAir], false, "!00000002", 4, true)]);

        var html = await RenderAsync<ConnectionView>();

        Assert.Equal(2, html.Split("Do not approve this").Length - 1);
        Assert.DoesNotContain("data-testid=\"approval-approve\"", html);
        Assert.DoesNotContain("data-testid=\"approve-refused\"", html);
        Assert.Contains("data-testid=\"forget-refused\"", html); // it can be removed all the same
        Assert.Contains("data-testid=\"approval-deny\"", html);

        // Two that nobody here has: said, and left to the admin.
        _overview = new([new PendingApproval(ApprovalKinds.History, [foreign, TestIds.Channel("Elsewhere", Psk)], asker, "!00000001", "Mal", 6, false)], []);
        html = await RenderAsync<ConnectionView>();
        Assert.Contains("Nobody but its members can check that they are one", html);
        Assert.Contains("data-testid=\"approval-approve\"", html);
    }

    /// <summary>What a no kept is what a later yes approves, so it is said there as well.</summary>
    [Fact]
    public async Task ARefusedRequest_StillSaysWhatAYesWouldHold()
    {
        _services.Access = ServicesAccess.Admin;
        Build();
        var dm = KeyedConversationId.Direct(TestIds.Identity(3).PublicKey, TestIds.Identity(4).PublicKey).ToString();
        _overview = new([], [new ApprovalDecision(ApprovalKinds.Broadcast, [dm], false, "!00000002", 4, false, PeerNodes: ["!00002601"])]);

        var html = await RenderAsync<ConnectionView>();

        Assert.Contains("Also approves node number !00002601", html);
        Assert.Contains("data-testid=\"approve-refused\"", html);
    }
}
