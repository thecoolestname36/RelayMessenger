using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The push calls: channel proofs, sealed key uploads and the registration, against a fake Relay Services.</summary>
public class PushClientTests
{
    internal static readonly string PrivatePsk = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());

    private readonly FakeRelayServices _services = new();
    private readonly MeshIdentity _me;

    public PushClientTests()
    {
        var identity = new MeshIdentityService(new Mock<IStorageInterop>().Object, NullLogger<MeshIdentityService>.Instance);
        _me = identity.GetAsync().GetAwaiter().GetResult();
        _services.Handle = (_, route, _) => route switch
        {
            ServicesRoutes.PushCheck or ServicesRoutes.PushSubscribe => (200, new PushStatesResponse([], []), null),
            ServicesRoutes.PushLeases => (200, new PushLeaseStatus("x", true, true, false), null),
            _ => (200, null, null),
        };
    }

    private static ChannelConfig Private(string name = "Private") => new(name, PrivatePsk);

    [Fact]
    public async Task Check_ProvesEachChannelWithAFreshChallenge_BoundToTheIdentity()
    {
        var client = new PushClient(_services);
        await client.CheckAsync(_me, [Private(), new ChannelConfig("Open", "")]);

        var body = (PushCheckBody)_services.To(ServicesRoutes.PushCheck).Single().Body!;
        var entry = Assert.Single(body.Channels); // the channel with no encryption proves nothing and is left out
        Assert.Equal("Private", entry.Name);
        var challenge = _services.Privates[body.ChallengeId].Challenge;
        Assert.True(ChannelKeyProof.Verify(MeshCrypto.ExpandPsk(PrivatePsk), challenge, _me.PublicKey, "Private", Convert.FromBase64String(entry.Proof)));
    }

    [Fact]
    public async Task Subscribe_SendsAllDirects_AndTheMutedOnes()
    {
        var client = new PushClient(_services);
        await client.SubscribeAsync(_me, new PushSubscriptionInfo("https://push/e", "p", "a"), [Private()], allDirects: true, [7u, 9u, 7u]);

        var body = (PushRegistration)_services.To(ServicesRoutes.PushSubscribe).Single().Body!;
        Assert.True(body.AllDirects);
        Assert.Equal([7u, 9u], body.MutedDirects!);
        Assert.Equal("https://push/e", body.Endpoint);
    }

    [Fact]
    public async Task ChannelKey_UploadNeverReusesAPair()
    {
        var client = new PushClient(_services);
        var channel = Private();
        await client.AddChannelLeaseAsync(_me, channel);
        await client.AddChannelLeaseAsync(_me, channel);

        var uploads = _services.To(ServicesRoutes.PushLeases).Select(c => (PushLeaseBody)c.Body!).ToList();
        Assert.Equal(2, uploads.Count);
        Assert.NotEqual(uploads[0].ChallengeId, uploads[1].ChallengeId);   // a fresh challenge per upload
        Assert.NotEqual(uploads[0].ClientPublicKey, uploads[1].ClientPublicKey); // and a fresh one-time client pair
        Assert.NotEqual(uploads[0].SealedPsk, uploads[1].SealedPsk);
    }

    [Fact]
    public async Task ChannelKey_UploadIsSealed_AndOpensOnlyForItsChannelAndUploader()
    {
        var client = new PushClient(_services);
        var channel = Private();
        await client.AddChannelLeaseAsync(_me, channel);

        var upload = (PushLeaseBody)_services.To(ServicesRoutes.PushLeases).Single().Body!;
        Assert.DoesNotContain(PrivatePsk, upload.SealedPsk);
        var (priv, challenge) = _services.Privates[upload.ChallengeId];
        var opened = SealedPsk.Open(priv, challenge, upload.Conversation, _me.PublicKey, Convert.FromBase64String(upload.ClientPublicKey), Convert.FromBase64String(upload.SealedPsk));
        Assert.Equal(Convert.FromBase64String(PrivatePsk), opened);
        Assert.Equal(PushClient.ConversationOf(channel), upload.Conversation);
        Assert.Null(SealedPsk.Open(priv, challenge, "ch:1:0123456789abcdef:Other", _me.PublicKey, Convert.FromBase64String(upload.ClientPublicKey), Convert.FromBase64String(upload.SealedPsk)));
    }

    [Fact]
    public async Task AChannelWithNoKey_IsNeverUploaded()
    {
        var client = new PushClient(_services);
        var r = await client.AddChannelLeaseAsync(_me, new ChannelConfig("Open", "AA=="));
        Assert.Equal(ServicesErrors.Keyless, r.Code);
        Assert.Empty(_services.To(ServicesRoutes.PushLeases));
        Assert.Equal(0, _services.Challenges);
    }
}
