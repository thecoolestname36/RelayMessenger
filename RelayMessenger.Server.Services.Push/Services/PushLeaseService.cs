using System.Globalization;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Common.Challenges;
using RelayMessenger.Server.Services.Common.History;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.Push.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Services;

public sealed class PushLeaseService(IPushLeaseRepository leases, ISubscriptionRepository subscriptions, IKeptConversations kept,
    IIdentityChallenges challenges, IHubNotifier hub, TimeProvider time, ILogger<PushLeaseService> log) : IPushLeaseService
{
    // One writer at a time, so "the last lease went, forget the key" cannot race an upload. A change that has the gate runs to
    // its end whatever becomes of the request that asked for it: a caller going away must not leave a lease without its key,
    // or a key without a lease.
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<PushResult<PushLeaseStatus>> AddAsync(PushLeaseBody body, string ownerKey, CancellationToken ct = default)
    {
        if (!kept.IsEnabled) return PushFailure.NotReady();
        if (!KeyedConversationId.TryParse(body.Conversation, out var conversation) || conversation.IsDirect)
            return PushFailure.BadRequest("A push lease is for a channel; a direct message needs none.");
        if (conversation.IsKeyless) return PushFailure.Keyless();
        if (!await kept.IsKeptAsync(conversation, ct)) return PushFailure.NotKept();

        if (!TryDecode(ownerKey, RelayIdentityProof.KeyLength, out var ownerBytes)) return PushFailure.BadRequest("The identity key is unusable.");
        if (!TryDecode(body.ClientPublicKey, RelayIdentityProof.KeyLength, out var clientPublic) ||
            !TryDecodeBox(body.SealedPsk, out var box)) return PushFailure.WrongKey("The sealed key does not open.");
        if (challenges.Open(body.ChallengeId) is not { } opened) return PushFailure.ChallengeExpired();

        // The text of the conversation and the uploader's key are the associated data: a box for another chat or another user does not open.
        var psk = SealedPsk.Open(opened.OneTimePrivateKey, opened.Challenge, body.Conversation, ownerBytes, clientPublic, box);
        if (psk is null) return PushFailure.WrongKey("The sealed key does not open.");
        var expanded = MeshChannelKey.Expand(psk);
        if (expanded is null) return PushFailure.WrongKey("A PSK is 1, 16 or 32 bytes.");
        if (expanded.Length == 0) return PushFailure.Keyless();
        var computed = KeyedConversationId.ForChannel(conversation.ChannelName!, expanded);
        if (computed.ToString() != conversation.ToString()) return PushFailure.WrongKey("The key does not belong to this channel."); // hash or key id differ

        await _gate.WaitAsync(ct);
        try
        {
            // Asked again inside the gate: the last keeper may have left since the check above, and the drop that follows
            // an unkeep waits for this gate, so it finds what is stored here.
            if (!await kept.IsKeptAsync(conversation, CancellationToken.None)) return PushFailure.NotKept();
            var text = conversation.ToString();
            var added = await leases.AddLeaseAsync(new PushLease(text, ownerKey, time.GetUtcNow().ToUnixTimeMilliseconds()), CancellationToken.None);
            if (added && await leases.CountByOwnerAsync(ownerKey, CancellationToken.None) > ServicesLimits.MaxPushLeasesPerIdentity)
            {
                await leases.RemoveLeaseAsync(text, ownerKey, CancellationToken.None);
                return PushFailure.Busy("Too many notification leases.");
            }
            await leases.SetKeyAsync(text, expanded, CancellationToken.None);
        }
        finally { _gate.Release(); }
        await NudgeAsync(conversation);
        return await StatusAsync(conversation, ownerKey, CancellationToken.None);
    }

    public async Task<string[]> ListAsync(string ownerKey, CancellationToken ct = default)
        => [.. (await leases.GetByOwnerAsync(ownerKey, ct)).Select(l => l.Conversation)];

    public async Task<int> RemoveAllOfAsync(string ownerKey, CancellationToken ct = default)
    {
        IReadOnlyList<string> conversations;
        await _gate.WaitAsync(ct);
        try
        {
            conversations = await leases.RemoveByOwnerAsync(ownerKey, CancellationToken.None);
            foreach (var conversation in conversations) await ForgetKeyIfUnleasedAsync(conversation);
        }
        finally { _gate.Release(); }
        await NotifyAsync(conversations);
        return conversations.Count;
    }

    public async Task<PushResult<PushLeaseStatus>> RemoveForEveryoneAsync(string conversationText, string callerKey, CancellationToken ct = default)
    {
        if (!KeyedConversationId.TryParse(conversationText, out var conversation) || conversation.IsDirect)
            return PushFailure.BadRequest("A push lease is for a channel.");
        await DropAsync(conversation.ToString(), ct);
        await NudgeAsync(conversation);
        return await StatusAsync(conversation, callerKey, CancellationToken.None);
    }

    public async Task<PushAdminOverview> AdminOverviewAsync(CancellationToken ct = default)
    {
        var all = await leases.GetAllAsync(ct);
        return new PushAdminOverview([.. all.Select(l => new LeaseEntry(l.Conversation, NodeText(l.OwnerKey), l.OwnerKey, l.AtMs))],
            await subscriptions.CountAsync(ct));
    }

    public async Task<PushResult<CountResponse>> AdminClearAsync(AdminClearLeaseBody body, CancellationToken ct = default)
    {
        if (!KeyedConversationId.TryParse(body.Conversation, out var conversation) || conversation.IsDirect)
            return PushFailure.BadRequest("A push lease is for a channel.");
        var text = conversation.ToString();
        int count;
        await _gate.WaitAsync(ct);
        try
        {
            count = string.IsNullOrEmpty(body.Key)
                ? await leases.RemoveByConversationAsync(text, CancellationToken.None)
                : await leases.RemoveLeaseAsync(text, body.Key, CancellationToken.None) ? 1 : 0;
            await ForgetKeyIfUnleasedAsync(text);
        }
        finally { _gate.Release(); }
        if (count > 0) await NudgeAsync(conversation);
        return new CountResponse(count);
    }

    public async Task OnUnkeptAsync(KeyedConversationId conversation, CancellationToken ct = default)
    {
        if (!kept.IsEnabled || conversation.IsDirect) return; // a DM has no lease; with History off nothing is dropped
        await DropAsync(conversation.ToString(), ct);
        await NudgeAsync(conversation);
    }

    public async Task PruneUnkeptAsync(CancellationToken ct = default)
    {
        if (!kept.IsEnabled) return;
        var dropped = 0;
        foreach (var text in await leases.GetLeasedConversationsAsync(ct))
        {
            if (KeyedConversationId.TryParse(text, out var conversation) && await kept.IsKeptAsync(conversation, ct)) continue;
            await DropAsync(text, ct);
            dropped++;
        }
        if (dropped > 0) log.LogInformation("Dropped the push leases of {Count} channel(s) no longer kept", dropped);
    }

    public async Task OnRevokedAsync(string key, CancellationToken ct = default)
    {
        IReadOnlyList<string> conversations;
        await _gate.WaitAsync(ct);
        try
        {
            conversations = await leases.RemoveByOwnerAsync(key, CancellationToken.None);
            foreach (var conversation in conversations) await ForgetKeyIfUnleasedAsync(conversation);
        }
        finally { _gate.Release(); }
        await NotifyAsync(conversations);
    }

    private async Task<PushLeaseStatus> StatusAsync(KeyedConversationId conversation, string callerKey, CancellationToken ct)
    {
        var text = conversation.ToString();
        var key = await leases.GetKeyAsync(text, ct);
        var mine = (await leases.GetByConversationAsync(text, ct)).Any(l => l.OwnerKey == callerKey);
        var enabled = key is not null && kept.IsEnabled && await kept.IsKeptAsync(conversation, ct);
        return new PushLeaseStatus(text, enabled, mine, key is not null && MeshChannelKey.IsDefaultDerived(key));
    }

    private async Task DropAsync(string conversation, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await leases.RemoveByConversationAsync(conversation, CancellationToken.None);
            await leases.RemoveKeyAsync(conversation, CancellationToken.None);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Caller holds the gate.</summary>
    private async Task ForgetKeyIfUnleasedAsync(string conversation)
    {
        if ((await leases.GetByConversationAsync(conversation, CancellationToken.None)).Count == 0) await leases.RemoveKeyAsync(conversation, CancellationToken.None);
    }

    private async Task NotifyAsync(IEnumerable<string> conversations)
    {
        foreach (var text in conversations)
            if (KeyedConversationId.TryParse(text, out var conversation)) await NudgeAsync(conversation);
    }

    /// <summary>Tells the watchers after a change was stored. Never with the request's token, and a failing hub never fails the change.</summary>
    private async Task NudgeAsync(KeyedConversationId conversation)
    {
        try { await hub.StatusChangedAsync(conversation, CancellationToken.None); }
        catch (Exception ex) { log.LogWarning("Could not announce a notification change: {Error}", ex.GetType().Name); }
    }

    private static string NodeText(string key)
        => TryDecode(key, RelayIdentityProof.KeyLength, out var bytes) ? "!" + MeshNodeNumber.FromPublicKey(bytes).ToString("x8", CultureInfo.InvariantCulture) : "";

    private static bool TryDecode(string? base64, int length, out byte[] bytes)
    {
        bytes = new byte[length];
        return base64 is not null && Convert.TryFromBase64String(base64, bytes, out var written) && written == length;
    }

    private static bool TryDecodeBox(string? base64, out byte[] box)
    {
        box = new byte[SealedPsk.MaxBoxLength + 1];
        if (base64 is null || !Convert.TryFromBase64String(base64, box, out var written)) { box = []; return false; }
        box = box[..written];
        return true;
    }
}
