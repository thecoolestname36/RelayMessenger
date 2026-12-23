using Microsoft.AspNetCore.SignalR;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Hub;

/// <summary>Sends the hub's nudges. Nothing but a conversation id, a count or the state of an approval goes out: the hub never carries packets.</summary>
internal sealed class HubNotifier(IHubContext<RelayServicesHub> hub) : IHubNotifier
{
    public Task ApprovalChangedAsync(ApprovalNews news, string? asker = null, CancellationToken ct = default)
        => hub.Clients.Groups(asker is null
            ? [ServicesHub.ConversationGroup(news.Conversation)]
            : [ServicesHub.ConversationGroup(news.Conversation), ServicesHub.KeyGroup(asker)]).SendAsync(ServicesHub.ApprovalChanged, news, ct);

    public Task AdminChangedAsync(int pendingRequests, CancellationToken ct = default)
        => hub.Clients.Group(ServicesHub.AdminsGroup).SendAsync(ServicesHub.AdminChanged, pendingRequests, ct);

    public Task StatusChangedAsync(KeyedConversationId conversation, CancellationToken ct = default)
        => hub.Clients.Group(ServicesHub.ConversationGroup(conversation.ToString())).SendAsync(ServicesHub.StatusChanged, conversation.ToString(), ct);
}
