using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>
/// The push part of Relay Services (<c>ServicesRoutes.Push*</c>), authorised by the identity token. A channel is named by its
/// id and proved with this identity's member certificate (docs/no-server-keys-plan.md §2.9): nothing secret is sent, there is no
/// challenge, and no key is uploaded. Never throws: every call is a <see cref="ServicesResult"/>.
/// </summary>
public sealed class PushClient(IRelayServicesClient services, ConversationIds ids)
{
    /// <summary>Whether the channel has a key to prove membership with: an unencrypted channel has none.</summary>
    public bool CanProve(ChannelConfig channel) => ids.Channel(channel) is { IsKeyless: false };

    public async Task<ServicesResult<VapidResponse>> GetVapidKeyAsync(CancellationToken ct = default)
        => await services.SendAsync<VapidResponse>(HttpMethod.Get, ServicesRoutes.PushVapid, ct: ct).ConfigureAwait(false);

    /// <summary><c>POST /push/check</c>: what a registration would answer, per requested channel and the push-enabled DMs.</summary>
    public Task<ServicesResult<PushStatesResponse>> CheckAsync(IReadOnlyList<ChannelConfig> channels, CancellationToken ct = default)
        => services.SendAsync<PushStatesResponse>(HttpMethod.Post, ServicesRoutes.PushCheck, new PushCheckBody(ProofsOf(channels)), ct);

    /// <summary>
    /// <c>POST /push/subscribe</c>: replaces this endpoint's whole registration; an empty channel set with no DMs removes it.
    /// <paramref name="mutedDirects"/> are the other people's public keys (64 lower-case hex).
    /// </summary>
    public Task<ServicesResult<PushStatesResponse>> SubscribeAsync(PushSubscriptionInfo subscription, IReadOnlyList<ChannelConfig> channels,
        bool allDirects, IReadOnlyCollection<string> mutedDirects, CancellationToken ct = default)
        => services.SendAsync<PushStatesResponse>(HttpMethod.Post, ServicesRoutes.PushSubscribe,
            new PushRegistration(subscription.Endpoint, subscription.P256dh, subscription.Auth, ProofsOf(channels), allDirects,
                mutedDirects.Distinct().Take(ServicesLimits.MaxConversations).ToArray()), ct);

    /// <summary><c>POST /push/unsubscribe</c>.</summary>
    public Task<ServicesResult> UnsubscribeAsync(string endpoint, CancellationToken ct = default)
        => services.SendAsync(HttpMethod.Post, ServicesRoutes.PushUnsubscribe, new PushUnregisterBody(endpoint), ct);

    // Every channel that has a key, each with the certificate of this identity.
    private ConversationProof[] ProofsOf(IReadOnlyList<ChannelConfig> channels)
        => channels.Select(c => ids.Channel(c) is { IsKeyless: false } id && ids.CertificateOf(c) is { } cert ? new ConversationProof(id.ToString(), cert) : null)
            .OfType<ConversationProof>()
            .Take(ServicesLimits.MaxConversations)
            .ToArray();
}
