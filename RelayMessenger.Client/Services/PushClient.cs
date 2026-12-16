using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>
/// The push part of Relay Services (<c>ServicesRoutes.Push*</c>), authorised by the identity token. Proofs of a channel's PSK
/// use a fresh <c>/auth/challenge</c> (<see cref="ChannelKeyProof"/>, bound to our identity key); a channel's key is uploaded
/// sealed (<see cref="SealedPsk"/>) to a fresh challenge <b>per upload</b>, so a one-time pair is never reused. Never throws:
/// every call is a <see cref="ServicesResult"/>.
/// </summary>
public sealed class PushClient(IRelayServicesClient services)
{
    /// <summary>Whether this browser can prove it holds the channel's key: an unencrypted channel has none.</summary>
    public static bool CanProve(ChannelConfig channel) => MeshCrypto.ExpandPsk(channel.Psk).Length > 0;

    /// <summary>The conversation id Services know a channel by (<c>KeyedConversationId</c>, text form).</summary>
    public static string ConversationOf(ChannelConfig channel) => KeyedConversationId.ForChannel(channel.Name, MeshCrypto.ExpandPsk(channel.Psk)).ToString();

    public async Task<ServicesResult<VapidResponse>> GetVapidKeyAsync(CancellationToken ct = default)
        => await services.SendAsync<VapidResponse>(HttpMethod.Get, ServicesRoutes.PushVapid, ct: ct).ConfigureAwait(false);

    /// <summary><c>POST /push/check</c>: what a registration would answer, per requested channel and the push-enabled DMs.</summary>
    public async Task<ServicesResult<PushStatesResponse>> CheckAsync(MeshIdentity identity, IReadOnlyList<ChannelConfig> channels, CancellationToken ct = default)
    {
        var proved = await ProveAsync(identity, channels, ct).ConfigureAwait(false);
        if (proved is null) return new ServicesResult<PushStatesResponse>(null, 0);
        return await services.SendAsync<PushStatesResponse>(HttpMethod.Post, ServicesRoutes.PushCheck,
            new PushCheckBody(proved.Value.ChallengeId, proved.Value.Entries), ct).ConfigureAwait(false);
    }

    /// <summary><c>POST /push/subscribe</c>: replaces this endpoint's whole registration; an empty channel set with no DMs removes it.</summary>
    public async Task<ServicesResult<PushStatesResponse>> SubscribeAsync(MeshIdentity identity, PushSubscriptionInfo subscription,
        IReadOnlyList<ChannelConfig> channels, bool allDirects, IReadOnlyCollection<uint> mutedDirects, CancellationToken ct = default)
    {
        var proved = await ProveAsync(identity, channels, ct).ConfigureAwait(false);
        if (proved is null) return new ServicesResult<PushStatesResponse>(null, 0);
        return await services.SendAsync<PushStatesResponse>(HttpMethod.Post, ServicesRoutes.PushSubscribe,
            new PushRegistration(subscription.Endpoint, subscription.P256dh, subscription.Auth, proved.Value.ChallengeId,
                proved.Value.Entries, allDirects, mutedDirects.Distinct().Take(ServicesLimits.MaxConversations).ToArray()), ct).ConfigureAwait(false);
    }

    /// <summary><c>POST /push/unsubscribe</c>.</summary>
    public Task<ServicesResult> UnsubscribeAsync(string endpoint, CancellationToken ct = default)
        => services.SendAsync(HttpMethod.Post, ServicesRoutes.PushUnsubscribe, new PushUnregisterBody(endpoint), ct);

    /// <summary>
    /// <c>POST /push/leases</c>: uploads the channel's PSK sealed to a <b>fresh</b> challenge (a new one-time pair per call),
    /// bound to the conversation and our key. Never for a DM, a channel with no key or a public-key channel.
    /// </summary>
    public async Task<ServicesResult<PushLeaseStatus>> AddChannelLeaseAsync(MeshIdentity identity, ChannelConfig channel, CancellationToken ct = default)
    {
        if (!CanProve(channel)) return new ServicesResult<PushLeaseStatus>(null, 409, ServicesErrors.Keyless);
        var challenge = await services.GetChallengeAsync(ct).ConfigureAwait(false);
        if (challenge is null || !TryBytes(challenge.Challenge, out var bytes)) return new ServicesResult<PushLeaseStatus>(null, 0);
        var conversation = ConversationOf(channel);
        byte[] psk;
        try { psk = Convert.FromBase64String(channel.Psk.Trim()); }
        catch (FormatException) { return new ServicesResult<PushLeaseStatus>(null, 400, ServicesErrors.WrongKey); }
        (byte[] clientKey, byte[] box) sealedPsk;
        try { var s = SealedPsk.Seal(bytes, conversation, identity.PublicKey, psk); sealedPsk = (s.ClientPublicKey, s.Box); }
        catch (ArgumentException) { return new ServicesResult<PushLeaseStatus>(null, 400, ServicesErrors.WrongKey); }
        return await services.SendAsync<PushLeaseStatus>(HttpMethod.Post, ServicesRoutes.PushLeases,
            new PushLeaseBody(conversation, challenge.Id, Convert.ToBase64String(sealedPsk.clientKey), Convert.ToBase64String(sealedPsk.box)), ct).ConfigureAwait(false);
    }

    /// <summary><c>DELETE /push/leases/{conversation}</c>: the channel's notifications off for everyone (trusted).</summary>
    public Task<ServicesResult<PushLeaseStatus>> RemoveChannelLeaseForEveryoneAsync(string conversation, CancellationToken ct = default)
        => services.SendAsync<PushLeaseStatus>(HttpMethod.Delete, ServicesRoutes.WithConversation(ServicesRoutes.PushLease, conversation), ct: ct);

    private async Task<(string ChallengeId, PushChannelEntry[] Entries)?> ProveAsync(MeshIdentity identity, IReadOnlyList<ChannelConfig> channels, CancellationToken ct)
    {
        var challenge = await services.GetChallengeAsync(ct).ConfigureAwait(false);
        if (challenge is null || !TryBytes(challenge.Challenge, out var bytes)) return null;
        var entries = channels.Where(CanProve)
            .Select(c => new PushChannelEntry(c.Name,
                Convert.ToBase64String(ChannelKeyProof.Compute(MeshCrypto.ExpandPsk(c.Psk), bytes, identity.PublicKey, c.Name))))
            .Take(ServicesLimits.MaxConversations)
            .ToArray();
        return (challenge.Id, entries);
    }

    private static bool TryBytes(string base64, out byte[] bytes)
    {
        try { bytes = Convert.FromBase64String(base64); return true; }
        catch (FormatException) { bytes = []; return false; }
    }
}
