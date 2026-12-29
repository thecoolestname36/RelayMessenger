using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.AspNetCore.Components.Web;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.History;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client;
using RelayMessenger.Client.Interops;
using Microsoft.Extensions.Options;
using RelayMessenger.Client.Options;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

// Add services to the container.

builder.Services.AddScoped<IStorageInterop, StorageInterop>();
builder.Services.AddScoped<ISavedRows, SavedRowsInterop>();
builder.Services.AddScoped<IScreen, ScreenInterop>();
builder.Services.AddScoped<ILaterLibraries, LaterLibraries>();
// Optional, git-ignored overrides on a development machine (wwwroot/appsettings.Local.json), e.g. a custom map style URL. Missing is fine.
// A deployment has appsettings.Production.json, so there nobody waits for a file that is not there.
if (!builder.HostEnvironment.IsProduction()) await LoadOptionalLocalSettingsAsync(builder);

// Settings come from wwwroot/appsettings*.json via the options pattern (see Options/).
builder.Services.AddOptions<MqttOptions>().Bind(builder.Configuration.GetSection(MqttOptions.SectionName));
builder.Services.AddOptions<LocationSharingOptions>().Bind(builder.Configuration.GetSection(LocationSharingOptions.SectionName));
builder.Services.AddOptions<DefaultChannelOptions>().Bind(builder.Configuration.GetSection(DefaultChannelOptions.SectionName));
builder.Services.AddOptions<MapOptions>().Bind(builder.Configuration.GetSection(MapOptions.SectionName));
builder.Services.AddOptions<RelayServicesOptions>().Bind(builder.Configuration.GetSection(RelayServicesOptions.SectionName));

// Web clients connect over MQTT-over-WebSocket. Radios use the same WebSocket through the Meshtastic phone app, or the
// broker's TCP listener on the home network (MqttSettings:DeviceServer; empty = not offered).
builder.Services.AddScoped<IMqttService>(sp =>
{
    var mqtt = sp.GetRequiredService<IOptions<MqttOptions>>().Value;
    return new MqttService(
        () => new MQTTnet.MqttClientFactory().CreateMqttClient(), // a factory: a client that fails is replaced
        mqtt.BrokerUrl,
        mqtt.Region,
        sp.GetRequiredService<ILogger<MqttService>>(),
        sp.GetRequiredService<MeshIdentityService>(),
        sp.GetRequiredService<ChannelService>(),
        sp.GetRequiredService<ChannelKeyring>(),
        sp.GetRequiredService<MeshGate>());
});
// The lock in front of msh/. The approvals are asked for late: what is behind them is made after the MQTT service.
builder.Services.AddScoped(sp =>
{
    var channels = sp.GetRequiredService<ChannelService>();
    return new MeshGate(sp.GetRequiredService<MeshIdentityService>(), channels, new BroadcastRule(channels,
        sp.GetRequiredService<RelayMessenger.Client.Services.Direct.DeliveryModeService>(), () => sp.GetRequiredService<RelayMessenger.Client.Services.Approvals.IApprovalStates>()));
});
// Relay Services (docs/relay-services-plan.md §3): approvals, history and push over REST and the hub; inert without RelayServices:Url.
builder.Services.AddScoped<RelayMessenger.Client.Services.RelayServices.IRelayServicesClient, RelayMessenger.Client.Services.RelayServices.RelayServicesClient>();
builder.Services.AddScoped<RelayMessenger.Client.Services.Notifications.INotificationAskService>(sp =>
{
    var location = sp.GetRequiredService<LocationSharingService>(); // its ask goes first
    return new NotificationAskService(sp.GetRequiredService<RelayMessenger.Client.Services.Notifications.IChatNotifications>(),
        () => location.AskFor is not null, h => location.OnChanged += h, sp.GetRequiredService<IStorageInterop>());
});
builder.Services.AddScoped<RelayMessenger.Client.Services.Notifications.IChatNotifications>(sp => sp.GetRequiredService<NotificationService>());
// The router holds the DMs that wait for their sender's key.
builder.Services.AddScoped<RelayMessenger.Client.Services.Notifications.IHeldDirects>(sp => sp.GetRequiredService<MessageRouterService>());
builder.Services.AddScoped<AppNavigationState>();
builder.Services.AddScoped<IBrowserHistory, BrowserHistoryInterop>();
// One active tab per browser: only that tab runs as the node (Shared/ActiveTabGate.razor).
builder.Services.AddScoped<ITabLock, TabLockInterop>();
builder.Services.AddScoped<BackNavigation>();
builder.Services.AddScoped<NodeService>();
builder.Services.AddScoped<MeshIdentityService>();
builder.Services.AddScoped<ChannelService>();
// A channel's keys and member certificates, of both its sides, derived once and kept in memory.
builder.Services.AddScoped<ChannelKeyring>();
// How Relay Services name a conversation (a channel by its two sides, a DM by the two public keys) and what proves we are in it.
// A channel's Broadcast side is named once a Broadcast message was seen in it, too. The messages are asked for only then, not at
// construction: the router that keeps them asks for approvals itself.
builder.Services.AddScoped<ConversationIds>(sp => new ConversationIds(
    sp.GetRequiredService<ChannelService>(),
    sp.GetRequiredService<MeshIdentityService>(),
    sp.GetRequiredService<NodeService>(),
    sp.GetRequiredService<ChannelKeyring>(),
    name => sp.GetRequiredService<ConversationService>().GetMessages(ConversationKey.ForChannel(name))
        .Any(m => m.Mode == RelayMessenger.Client.Services.Direct.DeliveryMode.Broadcast)));
// What an admin has approved (docs/approvals-contract.md §4).
builder.Services.AddScoped<RelayMessenger.Client.Services.Approvals.ApprovalsClient>();
builder.Services.AddScoped<RelayMessenger.Client.Services.Approvals.IApprovalStates>(sp => sp.GetRequiredService<RelayMessenger.Client.Services.Approvals.ApprovalsClient>());
builder.Services.AddScoped<ChannelInvites>();
// Paces every publish to the relay's rate limit (RelayProtocol); the router sends through it.
builder.Services.AddScoped<OutboundQueue>(sp => new OutboundQueue(sp.GetRequiredService<IMqttService>(), sp.GetRequiredService<ILogger<OutboundQueue>>()));
// Chat kept on this device (IndexedDB), with what was deleted; the router restores it before it connects.
builder.Services.AddScoped<IMessageStore, MessageStoreInterop>();
// The node database saves on the archive's page-hide hook too, so the two never disagree after a close.
builder.Services.AddScoped<MessageArchive>(sp =>
{
    var archive = ActivatorUtilities.CreateInstance<MessageArchive>(sp);
    archive.AddPageHideFlush(sp.GetRequiredService<NodeService>().FlushAsync);
    return archive;
});
builder.Services.AddScoped<OwnLocation>();
builder.Services.AddScoped<MessageRouterService>();
builder.Services.AddScoped<SavedList>();
builder.Services.AddScoped<ConversationService>(sp =>
{
    var conversations = ActivatorUtilities.CreateInstance<ConversationService>(sp);
    sp.GetRequiredService<MessageArchive>().AddPageHideFlush(conversations.SaveListAsync);
    return conversations;
});
// Messages to a person: how the user sends in each, the requests that wait, and contact links.
builder.Services.AddScoped<RelayMessenger.Client.Services.Direct.DeliveryModeService>();
builder.Services.AddScoped<RelayMessenger.Client.Services.Direct.ContactLinks>();
builder.Services.AddScoped<RelayMessenger.Client.Services.Direct.ContactInvites>();
// History sync (docs/history-sync-plan.md): holes streamed newest first. Created early (Pages/Index.razor) so it sees every connect.
builder.Services.AddScoped<IPageVisibility, PageVisibilityInterop>();
builder.Services.AddScoped<HistorySync>(sp =>
{
    var archive = sp.GetRequiredService<MessageArchive>();
    var router = sp.GetRequiredService<MessageRouterService>();
    var sync = new HistorySync(
        sp.GetRequiredService<IMqttService>(),
        sp.GetRequiredService<RelayMessenger.Client.Services.RelayServices.IRelayServicesClient>(),
        (topic, payload, at, sender) => router.HandleReplayedAsync(topic, payload, at, sender),
        sp.GetRequiredService<ChannelService>(),
        sp.GetRequiredService<ConversationService>(),
        sp.GetRequiredService<MeshIdentityService>(),
        sp.GetRequiredService<ConversationIds>(),
        sp.GetRequiredService<IStorageInterop>(),
        sp.GetRequiredService<RelayMessenger.Client.Services.Approvals.ApprovalsClient>(),
        router.SetStreaming,
        archive.AddPageHideFlush,
        sp.GetRequiredService<IPageVisibility>(),
        sp.GetRequiredService<ILogger<HistorySync>>(),
        router.SaveHeldAsync,
        archive.FlushAsync);
    router.LiveHandled += sync.OnLiveHandled;
    archive.DataLost += sync.OnSavedMessagesLost; // the next page load gets them from the relay again
    return sync;
});
builder.Services.AddScoped<GeolocationInterop>();
builder.Services.AddScoped<LocationSharingService>();
builder.Services.AddScoped<HistoryLinks>();
builder.Services.AddScoped<MeshMapInterop>();
builder.Services.AddScoped(_ => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
builder.Services.AddScoped<ILayerStore, LayerStoreInterop>();
builder.Services.AddScoped<MapLayerService>();
builder.Services.AddScoped<MapOverlayService>();
builder.Services.AddScoped<MapChannelSelection>();
builder.Services.AddScoped<MapStartView>();
builder.Services.AddScoped<MapChatDock>();
builder.Services.AddScoped<UpdateCheckService>();
// Push notifications (docs/relay-services-plan.md §3): inert without RelayServices:Url.
builder.Services.AddScoped<PushClient>();
builder.Services.AddScoped<INotificationInterop, NotificationInterop>();
builder.Services.AddScoped<RelayMessenger.Client.Services.Notifications.IChatDirectory, RelayMessenger.Client.Services.Notifications.ChatDirectory>();
builder.Services.AddScoped<NotificationService>();

await builder.Build().RunAsync();

static async Task LoadOptionalLocalSettingsAsync(WebAssemblyHostBuilder builder)
{
    try
    {
        using var http = new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) };
        using var response = await http.GetAsync("appsettings.Local.json");
        // A static host may answer a missing file with the SPA fallback page, so check it is JSON.
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return;
        var json = await response.Content.ReadAsStringAsync();
        builder.Configuration.AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)));
    }
    catch (Exception)
    {
        // No local overrides.
    }
}
