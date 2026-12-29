using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.Push.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Services;

public sealed class SubscriptionService(ISubscriptionRepository subscriptions, IMembership membership, TimeProvider time, Microsoft.Extensions.Options.IOptions<Options.PushOptions>? options = null) : ISubscriptionService
{
    public async Task<PushFailure?> RegisterAsync(PushRegistration registration, string key, CancellationToken ct = default)
    {
        if (!EndpointPolicy.IsAllowed(registration.Endpoint, options?.Value.ExtraEndpointOrigins)) return PushFailure.BadRequest("endpoint");
        if (!WebPush.IsSubscriberKey(registration.P256dh)) return PushFailure.BadRequest("p256dh");
        if (!WebPush.TryDecode(registration.Auth, WebPush.AuthLength, out _)) return PushFailure.BadRequest("auth");
        if (!TryMutes(registration.MutedDirects, out var muted)) return PushFailure.BadRequest("mutedDirects");
        if (Verify(registration.Channels, key, out var channels) is { } refused) return refused;

        var subscription = new Subscription(key, registration.Endpoint, registration.P256dh, registration.Auth,
            [.. channels.Select(c => c.ToString())], registration.AllDirects, muted, time.GetUtcNow());
        return await subscriptions.ReplaceAsync(subscription, ServicesLimits.MaxEndpointsPerKey, ct) ? null : PushFailure.Busy();
    }

    public Task UnsubscribeAsync(string key, string endpoint, CancellationToken ct = default) => subscriptions.RemoveAsync(key, endpoint, ct);

    private static bool TryMutes(string[]? entries, out string[] muted)
    {
        muted = [];
        if (entries is null) return true;
        var list = new List<string>();
        foreach (var entry in entries)
        {
            if (!ChannelKeyId.IsValid(entry)) return false;
            if (!list.Contains(entry)) list.Add(entry);
        }
        muted = [.. list];
        return true;
    }

    /// <summary>
    /// Every entry must be a channel's Direct side (<c>dc:</c>), with a member certificate that verifies for the caller
    /// (<see cref="IMembership"/>). One bad entry refuses the whole request. A channel not approved for notifications is no error: it
    /// is stored and filtered at send time.
    /// </summary>
    private PushFailure? Verify(ConversationProof[] entries, string key, out List<KeyedConversationId> ids)
    {
        ids = [];
        if (entries is null || entries.Any(e => e?.Id is null)) return PushFailure.BadRequest("channels");
        var keyBytes = new byte[RelayIdentityProof.KeyLength];
        if (!Convert.TryFromBase64String(key, keyBytes, out var length) || length != keyBytes.Length) return PushFailure.BadRequest("The identity key is unusable.");

        foreach (var entry in entries)
        {
            if (!KeyedConversationId.TryParse(entry.Id, out var id) || id.ChannelId is null) return PushFailure.BadRequest("channels");
            if (ids.Contains(id)) continue;
            if (!membership.IsMember(keyBytes, id, entry.Proof)) return PushFailure.WrongKey("The member certificate does not verify.");
            ids.Add(id);
        }
        return null;
    }
}
