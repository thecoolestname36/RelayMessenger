using Microsoft.AspNetCore.SignalR;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Hub;

/// <summary>Sends the hub's nudges. Nothing but a conversation id or a count goes out: the hub never carries packets.</summary>
internal sealed class HubNotifier(IHubContext<RelayServicesHub> hub) : IHubNotifier
{
    public Task AccessChangedAsync(string key, CancellationToken ct = default)
        => hub.Clients.Group(ServicesHub.KeyGroup(key)).SendAsync(ServicesHub.AccessChanged, ct);

    public Task AdminChangedAsync(int pendingRequests, CancellationToken ct = default)
        => hub.Clients.Group(ServicesHub.AdminsGroup).SendAsync(ServicesHub.AdminChanged, pendingRequests, ct);

    public Task StatusChangedAsync(KeyedConversationId conversation, CancellationToken ct = default)
        => hub.Clients.Group(ServicesHub.ConversationGroup(conversation.ToString())).SendAsync(ServicesHub.StatusChanged, conversation.ToString(), ct);
}
