using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Hub;

/// <summary>
/// The Services hub (<see cref="ServicesHub"/>): token-authorised; on connect the key's group and, for an admin, the admins'
/// group; <c>Watch</c> sets the conversation groups. It only ever nudges (no argument but a conversation id or a count): it
/// never carries packets. At most <see cref="ServicesLimits.MaxHubConnectionsPerKey"/> connections per key.
/// </summary>
[Authorize(Policy = ServicesAuth.Proven)]
internal sealed class RelayServicesHub(ITrustedUsers trust, HubConnectionLimiter limiter) : Microsoft.AspNetCore.SignalR.Hub
{
    private const string CountedItem = "counted";
    private const string WatchedItem = "watched";

    public override async Task OnConnectedAsync()
    {
        var key = Context.User!.GetIdentityKey()!;
        if (!limiter.TryEnter(key))
        {
            Context.Abort();
            return;
        }
        Context.Items[CountedItem] = true;
        await Groups.AddToGroupAsync(Context.ConnectionId, ServicesHub.KeyGroup(key));
        if (await trust.GetTrustAsync(key, Context.ConnectionAborted) == TrustLevel.Admin)
            await Groups.AddToGroupAsync(Context.ConnectionId, ServicesHub.AdminsGroup);
        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        if (Context.Items.ContainsKey(CountedItem)) limiter.Leave(Context.User!.GetIdentityKey()!);
        return base.OnDisconnectedAsync(exception);
    }

    /// <summary>Replaces this connection's conversation groups. Unparseable ids and DMs without the token's node are skipped; at most <see cref="ServicesLimits.MaxConversations"/> are taken.</summary>
    public async Task Watch(string[] conversations)
    {
        var node = Context.User!.GetNode();
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in (conversations ?? []).Take(ServicesLimits.MaxConversations))
        {
            if (!KeyedConversationId.TryParse(text, out var id)) continue;
            if (id.IsDirect && (node is null || !id.Includes(node.Value))) continue;
            wanted.Add(id.ToString());
        }

        var current = Context.Items.TryGetValue(WatchedItem, out var value) && value is HashSet<string> set ? set : [];
        foreach (var gone in current.Except(wanted))
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, ServicesHub.ConversationGroup(gone));
        foreach (var added in wanted.Except(current))
            await Groups.AddToGroupAsync(Context.ConnectionId, ServicesHub.ConversationGroup(added));
        Context.Items[WatchedItem] = wanted;
    }
}
