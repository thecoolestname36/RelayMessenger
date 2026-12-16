using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Options;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>
/// The push service's HTTP API (RelayMessenger.Shared/PushMessages.cs). Each POST takes a fresh challenge and answers it: the
/// identity proof (the private key never leaves the browser) and, per channel, the proof of its PSK and its notifications
/// key. Every call throws when the service can't be reached or refuses it.
/// </summary>
public sealed class PushClient(HttpClient http, IOptions<PushServiceOptions> options)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly HttpClient _http = http;
    private readonly string _url = options.Value.Url.Trim().TrimEnd('/');

    /// <summary>Whether this browser can prove it holds the channel's key: an unencrypted channel has none.</summary>
    public static bool CanProve(ChannelConfig channel) => MeshCrypto.ExpandPsk(channel.Psk).Length > 0;

    /// <summary><c>GET /vapid</c>: the service's public key (base64url).</summary>
    public async Task<string> GetVapidKeyAsync()
        => (await GetAsync<PushVapidResponse>("/vapid").ConfigureAwait(false)).PublicKey
           ?? throw new HttpRequestException("The notification service sent no VAPID key.");

    /// <summary><c>POST /check</c>: channel name → allowed or unlisted.</summary>
    public async Task<IReadOnlyDictionary<string, string>> CheckAsync(MeshIdentity identity, IReadOnlyList<ChannelConfig> channels)
    {
        var (key, id, answer, proofs) = await ProveAsync(identity, channels).ConfigureAwait(false);
        var response = await PostAsync<PushCheckRequest, PushCheckResponse>("/check", new(key, id, answer, proofs)).ConfigureAwait(false);
        return response.Results ?? throw new HttpRequestException("The notification service sent no results.");
    }

    /// <summary><c>POST /subscribe</c>: replaces the channel set of this key and endpoint; an empty set removes the endpoint.</summary>
    public async Task<PushSubscribeResponse> SubscribeAsync(MeshIdentity identity, PushSubscriptionInfo subscription,
        IReadOnlyList<ChannelConfig> channels)
    {
        var (key, id, answer, proofs) = await ProveAsync(identity, channels).ConfigureAwait(false);
        return await PostAsync<PushSubscribeRequest, PushSubscribeResponse>("/subscribe",
            new(key, id, answer, subscription.Endpoint, subscription.P256dh, subscription.Auth, proofs)).ConfigureAwait(false);
    }

    private async Task<(string Key, string Id, string Answer, IReadOnlyList<PushChannelProof> Channels)> ProveAsync(
        MeshIdentity identity, IReadOnlyList<ChannelConfig> channels)
    {
        var response = await GetAsync<PushChallengeResponse>("/challenge").ConfigureAwait(false);
        var challenge = Convert.FromBase64String(response.Challenge ?? "");
        var answer = RelayIdentityProof.Answer(identity.PrivateKey, challenge, response.Id)
                     ?? throw new HttpRequestException("The notification service sent an unusable challenge.");
        var proofs = channels.Where(CanProve)
            .Select(c => new PushChannelProof(c.Name,
                Convert.ToBase64String(PushProof.Compute(MeshCrypto.ExpandPsk(c.Psk), challenge, c.Name)), c.PushKey ?? ""))
            .ToList();
        return (Convert.ToBase64String(identity.PublicKey), response.Id, Convert.ToBase64String(answer), proofs);
    }

    private async Task<T> GetAsync<T>(string path)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        return await _http.GetFromJsonAsync<T>(_url + path, timeout.Token).ConfigureAwait(false)
               ?? throw new HttpRequestException("The notification service sent an empty answer.");
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest request)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        using var response = await _http.PostAsJsonAsync(_url + path, request, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TResponse>(timeout.Token).ConfigureAwait(false)
               ?? throw new HttpRequestException("The notification service sent an empty answer.");
    }
}
