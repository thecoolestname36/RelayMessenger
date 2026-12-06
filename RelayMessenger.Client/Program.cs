using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Components.Web;
using RelayMessenger.Client.Services;
using RelayMessenger.Client;
using RelayMessenger.Client.Interops;
using Microsoft.JSInterop;
using Microsoft.Extensions.Options;
using RelayMessenger.Client.Options;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

// Add services to the container.

builder.Services.AddScoped<IStorageInterop, StorageInterop>();
// Optional, git-ignored local overrides (wwwroot/appsettings.Local.json), e.g. a custom map style URL.
// Deployments write the same file (or a real appsettings.json) at publish time. Missing is fine.
await LoadOptionalLocalSettingsAsync(builder);

// Settings come from wwwroot/appsettings*.json via the options pattern (see Options/).
builder.Services.AddOptions<MqttOptions>().Bind(builder.Configuration.GetSection(MqttOptions.SectionName));
builder.Services.AddOptions<LocationSharingOptions>().Bind(builder.Configuration.GetSection(LocationSharingOptions.SectionName));
builder.Services.AddOptions<DefaultChannelOptions>().Bind(builder.Configuration.GetSection(DefaultChannelOptions.SectionName));
builder.Services.AddOptions<MapOptions>().Bind(builder.Configuration.GetSection(MapOptions.SectionName));

// Web clients connect over MQTT-over-WebSocket. Radios use the same WebSocket through the Meshtastic phone app, or the
// broker's TCP listener on the home network (MqttSettings:DeviceServer; empty = not offered).
builder.Services.AddScoped<IMqttService>(sp =>
{
    var mqtt = sp.GetRequiredService<IOptions<MqttOptions>>().Value;
    return new MqttService(
        new MQTTnet.MqttClientFactory().CreateMqttClient(),
        mqtt.BrokerUrl,
        mqtt.Region,
        sp.GetRequiredService<ILogger<MqttService>>(),
        sp.GetRequiredService<MeshIdentityService>());
});
builder.Services.AddScoped<AppNavigationState>();
builder.Services.AddScoped<IBrowserHistory, BrowserHistoryInterop>();
// One active tab per browser: only that tab runs as the node (Shared/ActiveTabGate.razor).
builder.Services.AddScoped<ITabLock, TabLockInterop>();
builder.Services.AddScoped<BackNavigation>();
builder.Services.AddScoped<NodeService>();
builder.Services.AddScoped<MeshIdentityService>();
builder.Services.AddScoped<ChannelService>();
builder.Services.AddScoped<ChannelInvites>();
// Paces every publish to the relay's rate limit (RelayProtocol); the router sends through it.
builder.Services.AddScoped<OutboundQueue>(sp => new OutboundQueue(sp.GetRequiredService<IMqttService>(), sp.GetRequiredService<ILogger<OutboundQueue>>()));
// Chat kept on this device (IndexedDB), with what was deleted; the router restores it before it connects.
builder.Services.AddScoped<IMessageStore, MessageStoreInterop>();
builder.Services.AddScoped<MessageArchive>();
builder.Services.AddScoped<MessageRouterService>();
builder.Services.AddScoped<ConversationService>();
// History on request: summary on connect, fetch when a thread or the map opens (see docs/history-plan.md).
builder.Services.AddScoped<RelayHistoryService>(sp =>
{
    var conversations = sp.GetRequiredService<ConversationService>();
    var history = new RelayHistoryService(
        sp.GetRequiredService<IMqttService>(),
        sp.GetRequiredService<ChannelService>(),
        sp.GetRequiredService<MeshIdentityService>(),
        sp.GetRequiredService<IStorageInterop>(),
        () => conversations.GetConversations().Where(c => c.Key.DirectNode.HasValue).Select(c => c.Key.DirectNode!.Value).ToList(),
        sp.GetRequiredService<ILogger<RelayHistoryService>>());
    // A DM from someone new that the relay stored while we were away gets its thread (and so its dot and history).
    history.DirectConversationsFound += peers =>
    {
        var archive = sp.GetRequiredService<MessageArchive>();
        // A thread the user deleted stays away, unless the relay stored a message newer than the deletion (written while
        // we were away; live traffic brings it back by itself).
        foreach (var peer in peers)
        {
            var key = ConversationKey.ForDirect(peer);
            if (!archive.Tombstones.StaysDeleted(key, history.GetStatus(key)?.NewestMs)) conversations.EnsureThread(key);
        }
    };
    return history;
});
builder.Services.AddScoped<GeolocationInterop>();
builder.Services.AddScoped<LocationSharingService>();
builder.Services.AddScoped<MeshMapInterop>();
builder.Services.AddScoped(_ => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });
builder.Services.AddScoped<ILayerStore, LayerStoreInterop>();
builder.Services.AddScoped<MapLayerService>();
builder.Services.AddScoped<MapOverlayService>();
builder.Services.AddScoped<MapChatDock>();
builder.Services.AddScoped<UpdateCheckService>();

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
