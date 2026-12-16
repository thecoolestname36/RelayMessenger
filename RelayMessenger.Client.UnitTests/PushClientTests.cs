using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Options;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>A stand-in for the push service that checks the identity and PSK proofs as the real one does.</summary>
internal sealed class FakePushService : HttpMessageHandler
{
    public const string Url = "https://push.test";
    public const string VapidKey = "BFakeVapidKey";

    // Channel name → PSK and ApiKey the service is configured with.
    public Dictionary<string, (string Psk, string ApiKey)> Channels { get; } = [];
    public List<string> Calls { get; } = [];
    public List<PushCheckRequest> Checks { get; } = [];
    public List<PushSubscribeRequest> Subscribes { get; } = [];
    public bool Down { get; set; }
    /// <summary>While set, no request is answered until it completes.</summary>
    public TaskCompletionSource? Hold { get; set; }
    public List<string> Log { get; set; } = [];

    private readonly Dictionary<string, (byte[] PrivateKey, byte[] Challenge)> _challenges = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        lock (Calls) Calls.Add($"{request.Method} {path}");
        if (Hold is { } hold) await hold.Task.WaitAsync(ct);
        if (Down) throw new HttpRequestException("down");

        switch (path)
        {
            case "/vapid":
                return Json(new PushVapidResponse(VapidKey));
            case "/challenge":
                var (priv, challenge) = RelayIdentityProof.CreateChallenge();
                var id = Guid.NewGuid().ToString("N");
                lock (_challenges) _challenges[id] = (priv, challenge);
                return Json(new PushChallengeResponse(id, Convert.ToBase64String(challenge)));
            case "/check":
                var check = (await request.Content!.ReadFromJsonAsync<PushCheckRequest>(ct))!;
                if (!Identified(check.Key, check.Id, check.Answer)) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                lock (Checks) Checks.Add(check);
                return Json(new PushCheckResponse(check.Channels.ToDictionary(c => c.Name,
                    c => Allowed(check.Id, c) ? PushResults.Allowed : PushResults.Unlisted)));
            case "/subscribe":
                var subscribe = (await request.Content!.ReadFromJsonAsync<PushSubscribeRequest>(ct))!;
                if (!Identified(subscribe.Key, subscribe.Id, subscribe.Answer)) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                lock (Subscribes) Subscribes.Add(subscribe);
                Log.Add($"subscribe:{string.Join(',', subscribe.Channels.Select(c => c.Name))}");
                var accepted = subscribe.Channels.Where(c => Allowed(subscribe.Id, c)).Select(c => c.Name).ToList();
                return Json(new PushSubscribeResponse(accepted, subscribe.Channels.Select(c => c.Name).Except(accepted).ToList()));
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private bool Identified(string key, string id, string answer)
    {
        lock (_challenges)
            return _challenges.TryGetValue(id, out var c) && RelayIdentityProof.Verify(c.PrivateKey, Convert.FromBase64String(key),
                c.Challenge, id, Convert.FromBase64String(answer));
    }

    private bool Allowed(string id, PushChannelProof proof)
    {
        byte[] challenge;
        lock (_challenges) challenge = _challenges[id].Challenge;
        return Channels.TryGetValue(proof.Name, out var channel) && channel.ApiKey == proof.ApiKey &&
               PushProof.Verify(MeshCrypto.ExpandPsk(channel.Psk), challenge, proof.Name, Convert.FromBase64String(proof.Proof));
    }

    private static HttpResponseMessage Json<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    public PushClient Client() => new(new HttpClient(this), Options());

    public static IOptions<PushServiceOptions> Options(string url = Url)
        => Microsoft.Extensions.Options.Options.Create(new PushServiceOptions { Url = url });
}

public class PushClientTests
{
    private const string Key = "abcdefghijklmnop";
    private readonly MeshIdentity _identity = MeshIdentity.FromPrivateKey(MeshCrypto.GenerateKeyPair().PrivateKey, "Long", "SH");

    [Fact]
    public async Task Check_ProvesTheIdentityAndEachPsk_AndSendsNoPrivateKey()
    {
        var service = new FakePushService { Channels = { ["Hiking"] = ("AQ==", Key), ["Other"] = ("AQ==", Key) } };
        var channels = new[]
        {
            new ChannelConfig("Hiking", "AQ==", PushKey: Key),
            new ChannelConfig("Other", "Ag==", PushKey: Key), // another PSK than the service's
            new ChannelConfig("Open", "", PushKey: Key),      // unencrypted: nothing to prove
        };

        var results = await service.Client().CheckAsync(_identity, channels);

        Assert.Equal(PushResults.Allowed, results["Hiking"]);
        Assert.Equal(PushResults.Unlisted, results["Other"]);
        var sent = Assert.Single(service.Checks);
        Assert.Equal(["Hiking", "Other"], sent.Channels.Select(c => c.Name));
        Assert.Equal(Convert.ToBase64String(_identity.PublicKey), sent.Key);
        Assert.DoesNotContain(Convert.ToBase64String(_identity.PrivateKey), System.Text.Json.JsonSerializer.Serialize(sent));
        Assert.Equal(["GET /challenge", "POST /check"], service.Calls);
    }

    [Fact]
    public async Task Subscribe_SendsTheSubscriptionAndTheChannels()
    {
        var service = new FakePushService { Channels = { ["Hiking"] = ("AQ==", Key) } };

        var response = await service.Client().SubscribeAsync(_identity,
            new PushSubscriptionInfo("https://fcm.googleapis.com/x", "p", "a"), [new ChannelConfig("Hiking", "AQ==", PushKey: Key)]);

        Assert.Equal(["Hiking"], response.Accepted);
        var sent = Assert.Single(service.Subscribes);
        Assert.Equal(("https://fcm.googleapis.com/x", "p", "a"), (sent.Endpoint, sent.P256dh, sent.Auth));
    }

    [Fact]
    public async Task AFailingServiceThrows()
    {
        var service = new FakePushService { Down = true };
        await Assert.ThrowsAsync<HttpRequestException>(() => service.Client().GetVapidKeyAsync());
    }
}
