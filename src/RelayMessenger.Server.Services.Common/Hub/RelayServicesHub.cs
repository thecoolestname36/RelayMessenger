using Microsoft.AspNetCore.Authorization;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Hub;

/// <summary>
/// The Services hub (<see cref="ServicesHub"/>): token-authorised; on connect the key's group and, for an admin, the admins'
/// group; <c>Watch</c> sets the conversation groups of the conversations the caller is a member of. It only ever nudges (no argument but a conversation id, a count or the
/// state of an approval): it never carries packets. At most <see cref="ServicesLimits.MaxHubConnectionsPerKey"/> connections per key.
/// </summary>
[Authorize(Policy = ServicesAuth.Proven)]
internal sealed class RelayServicesHub(ITrustedUsers trust, HubConnectionLimiter limiter, IMembership membership) : Microsoft.AspNetCore.SignalR.Hub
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
        try
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, ServicesHub.KeyGroup(key));
            if (await trust.GetTrustAsync(key, Context.ConnectionAborted) == TrustLevel.Admin)
                await Groups.AddToGroupAsync(Context.ConnectionId, ServicesHub.AdminsGroup);
            await base.OnConnectedAsync();
            Context.Items[CountedItem] = true;
        }
        catch
        {
            limiter.Leave(key); // SignalR reports no disconnect for a connection that failed here
            throw;
        }
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        if (Context.Items.ContainsKey(CountedItem)) limiter.Leave(Context.User!.GetIdentityKey()!);
        return base.OnDisconnectedAsync(exception);
    }

    /// <summary>
    /// Replaces this connection's conversation groups. An entry that does not parse or whose caller is not a member
    /// (<see cref="IMembership"/>) is skipped; at most <see cref="ServicesLimits.MaxConversations"/> are taken.
    /// </summary>
    public async Task Watch(ConversationProof[] conversations)
    {
        var key = Convert.FromBase64String(Context.User!.GetIdentityKey()!);
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in (conversations ?? []).Take(ServicesLimits.MaxConversations))
        {
            if (entry is null || !KeyedConversationId.TryParse(entry.Id, out var id)) continue;
            if (!membership.IsMember(key, id, entry.Proof)) continue;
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
