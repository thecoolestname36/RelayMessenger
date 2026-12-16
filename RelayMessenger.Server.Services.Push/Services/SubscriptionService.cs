using RelayMessenger.Server.Services.Common.Challenges;
using RelayMessenger.Server.Services.Common.History;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Server.Services.Push.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Services;

public sealed class SubscriptionService(IPushLeaseRepository leases, ISubscriptionRepository subscriptions, IKeptConversations kept,
    ITrustedUsers trust, IIdentityChallenges challenges, TimeProvider time, Microsoft.Extensions.Options.IOptions<Options.PushOptions>? options = null) : ISubscriptionService
{
    public async Task<PushResult<PushStatesResponse>> RegisterAsync(PushRegistration registration, string key, CancellationToken ct = default)
    {
        if (!EndpointPolicy.IsAllowed(registration.Endpoint, options?.Value.ExtraEndpointOrigins)) return PushFailure.BadRequest("endpoint");
        if (!WebPush.IsSubscriberKey(registration.P256dh)) return PushFailure.BadRequest("p256dh");
        if (!WebPush.TryDecode(registration.Auth, WebPush.AuthLength, out _)) return PushFailure.BadRequest("auth");
        var matched = await MatchAsync(registration.ChallengeId, registration.Channels, key, ct);
        if (matched.Failure is not null) return matched.Failure;

        var stored = matched.Value!.Where(m => m.Matched is not null && m.Leased).Select(m => new StoredChannel(m.Name, m.Matched!.Conversation)).ToArray();
        var subscription = new Subscription(key, registration.Endpoint, registration.P256dh, registration.Auth, stored, registration.AllDirects,
            [.. (registration.MutedDirects ?? []).Distinct()], time.GetUtcNow());
        if (!await subscriptions.ReplaceAsync(subscription, ServicesLimits.MaxEndpointsPerKey, ct))
            return PushFailure.Busy("Too many devices for this identity.");
        return await StatesAsync(matched.Value!, key, ct);
    }

    public async Task<PushResult<PushStatesResponse>> CheckAsync(PushCheckBody body, string key, CancellationToken ct = default)
    {
        var matched = await MatchAsync(body.ChallengeId, body.Channels, key, ct);
        return matched.Failure is not null ? matched.Failure : await StatesAsync(matched.Value!, key, ct);
    }

    public Task UnsubscribeAsync(string key, string endpoint, CancellationToken ct = default) => subscriptions.RemoveAsync(key, endpoint, ct);

    private sealed record Match(string Name, ChannelKeyEntry? Matched, bool Leased = true);

    /// <summary>
    /// Matches each entry's proof against the stored keys of that channel name (the proof covers the challenge and the
    /// caller's identity key). An unknown channel, a wrong proof and a wrong key all answer the same, so nobody can probe
    /// which channels or keys exist.
    /// </summary>
    private async Task<PushResult<Match[]>> MatchAsync(string challengeId, PushChannelEntry[] entries, string key, CancellationToken ct)
    {
        if (entries is null || entries.Any(e => e?.Name is null || e.Proof is null)) return PushFailure.BadRequest("channels");
        if (challenges.Open(challengeId) is not { } opened) return PushFailure.ChallengeExpired();
        var keyBytes = new byte[RelayIdentityProof.KeyLength];
        if (!Convert.TryFromBase64String(key, keyBytes, out var length) || length != keyBytes.Length) return PushFailure.BadRequest("The identity key is unusable.");

        var matches = new List<Match>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!seen.Add(entry.Name)) continue;
            var proof = new byte[ChannelKeyProof.Length];
            ChannelKeyEntry? found = null;
            if (Convert.TryFromBase64String(entry.Proof, proof, out var proofLength) && proofLength == ChannelKeyProof.Length)
                foreach (var candidate in await leases.GetKeysByNameAsync(entry.Name, ct))
                    if (ChannelKeyProof.Verify(candidate.Key, opened.Challenge, keyBytes, entry.Name, proof)) found ??= candidate;
            if (found is not null) { matches.Add(new Match(entry.Name, found)); continue; }
            // Nobody leased it: a proof of a default-derived key still tells the client the channel is trusted-only (never stored).
            var guess = Convert.TryFromBase64String(entry.Proof, proof, out proofLength) && proofLength == ChannelKeyProof.Length ? DefaultKeyMatch(entry.Name, keyBytes, opened.Challenge, proof) : null;
            matches.Add(new Match(entry.Name, guess, false));
        }
        return matches.ToArray();
    }

    private static ChannelKeyEntry? DefaultKeyMatch(string name, byte[] identityKey, byte[] challenge, byte[] proof)
    {
        for (var n = 1; n <= 255; n++)
        {
            var expanded = MeshChannelKey.Expand([(byte)n])!;
            if (!ChannelKeyProof.Verify(expanded, challenge, identityKey, name, proof)) continue;
            return new ChannelKeyEntry(KeyedConversationId.ForChannel(name, expanded).ToString(), expanded);
        }
        return null;
    }

    private async Task<PushStatesResponse> StatesAsync(Match[] matches, string key, CancellationToken ct)
    {
        var states = new List<PushChannelState>();
        foreach (var match in matches)
        {
            if (match.Matched is null) { states.Add(new PushChannelState(match.Name, null, false, false)); continue; }
            var trustedOnly = MeshChannelKey.IsDefaultDerived(match.Matched.Key);
            states.Add(new PushChannelState(match.Name, match.Matched.Conversation, match.Leased && await IsEnabledAsync(match.Matched.Conversation, trustedOnly, key, ct), trustedOnly));
        }

        var directs = new List<string>();
        if (kept.IsEnabled && Convert.TryFromBase64String(key, new byte[RelayIdentityProof.KeyLength], out _))
            directs.AddRange((await kept.GetKeptDirectsAsync(MeshNodeNumber.FromPublicKey(Convert.FromBase64String(key)), ct)).Select(d => d.ToString()));
        return new PushStatesResponse([.. states], [.. directs]);
    }

    /// <summary>Push-enabled for this key now: History keeps the chat, a lease holds its key, an approved user for a trusted-only channel, and the node is bound to this key when bound.</summary>
    private async Task<bool> IsEnabledAsync(string conversation, bool trustedOnly, string key, CancellationToken ct)
    {
        if (!kept.IsEnabled || !KeyedConversationId.TryParse(conversation, out var id) || !await kept.IsKeptAsync(id, ct)) return false;
        if (trustedOnly && await trust.GetTrustAsync(key, ct) < TrustLevel.Approved) return false;
        var node = MeshNodeNumber.FromPublicKey(Convert.FromBase64String(key));
        return await trust.GetBoundKeyAsync(node, ct) is not { } bound || bound == key;
    }
}
