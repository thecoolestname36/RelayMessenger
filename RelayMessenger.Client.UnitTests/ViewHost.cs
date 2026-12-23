using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.History;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Services.Notifications;
using RelayMessenger.Client.Services.RelayServices;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Renders a view of one app (<see cref="DirectPeer"/>) for real, without a browser.</summary>
internal sealed class ViewHost
{
    public readonly AppNavigationState Nav = new();

    /// <summary>Without an address unless a test makes it available: then history, notifications and approvals show.</summary>
    public readonly FakeRelayServices Services = new() { IsAvailable = false };

    public readonly Mock<IChatNotifications> Notes = new();

    /// <summary>The popup that asks about notifications.</summary>
    public readonly Mock<INotificationAskService> Ask = new();

    public readonly ChannelInvites Invites = new();

    public ViewHost()
    {
        Notes.SetupGet(n => n.IsAvailable).Returns(true);
        Notes.SetupGet(n => n.IsOffered).Returns(true);
        Notes.SetupGet(n => n.Permission).Returns("granted");
        Notes.Setup(n => n.GetState(It.IsAny<string>())).Returns(new ChatNotificationState(ChatNotificationAvailability.Hidden, false, ApprovalState.None));
    }

    public async Task<string> RenderAsync<T>(DirectPeer a, Dictionary<string, object?>? parameters = null) where T : IComponent
    {
        var storage = new Mock<IStorageInterop>().Object;
        var js = new Mock<IJSRuntime>().Object;
        var keyring = new ChannelKeyring();
        var ids = new ConversationIds(a.Channels, a.Identity, a.Nodes, keyring);
        var choices = new HistoryChoiceService(a.Channels, storage, a.Mqtt.Object, a.Identity);
        var approvals = new ApprovalsClient(Services, a.Identity, a.Channels, ids, storage);
        if (Services.IsAvailable) await approvals.RefreshAsync();
        await approvals.IdleAsync();
        var sync = new HistorySync(a.Mqtt.Object, Services, (_, _, _, _) => Task.CompletedTask, a.Channels, a.Conversations, choices, a.Identity, ids, storage, approvals);
        await using var provider = new ServiceCollection().AddSingleton(Nav).AddSingleton(a.Conversations).AddSingleton(a.Router).AddSingleton(a.Channels).AddSingleton(a.Nodes).AddSingleton(a.Delivery)
            .AddSingleton(a.Identity).AddSingleton(a.Archive).AddSingleton(a.Mqtt.Object).AddSingleton(keyring).AddSingleton(ids).AddSingleton(choices).AddSingleton(js)
            .AddSingleton<IRelayServicesClient>(Services).AddSingleton(Notes.Object).AddSingleton(Ask.Object).AddSingleton<IHeldDirects>(a.Router)
            .AddSingleton(Invites).AddSingleton(new ContactInvites(a.Router, a.Conversations, Nav, a.Nodes))
            .AddSingleton(new LocationSharingService(new GeolocationInterop(js), a.Router, storage, NullLogger<LocationSharingService>.Instance))
            .AddSingleton(sync).AddSingleton(approvals).AddSingleton(new RelayHistoryService(choices)).AddSingleton<NavigationManager>(new FixedAddress())
            .AddSingleton(new OwnLocation()).AddSingleton<Microsoft.Extensions.Logging.ILogger<Views.NodesView>>(NullLogger<Views.NodesView>.Instance)
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);
        try
        {
            return await renderer.Dispatcher.InvokeAsync(async () =>
            {
                var root = await renderer.RenderComponentAsync<T>(parameters is null ? ParameterView.Empty : ParameterView.FromDictionary(parameters));
                await approvals.IdleAsync();
                await Task.Yield(); // what was loaded meanwhile is drawn
                return System.Net.WebUtility.HtmlDecode(root.ToHtmlString());
            });
        }
        finally { sync.Dispose(); }
    }

    private sealed class FixedAddress : NavigationManager
    {
        public FixedAddress() => Initialize("https://app.test/", "https://app.test/");
    }
}
