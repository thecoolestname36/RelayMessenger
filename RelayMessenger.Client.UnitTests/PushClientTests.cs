using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The push calls: a certificate per channel and the registration, against a fake Relay Services (docs/no-server-keys-plan.md §2.9).</summary>
public class PushClientTests
{
    internal static readonly string PrivatePsk = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());

    private readonly FakeRelayServices _services = new();
    private readonly MeshIdentity _me;
    private readonly PushClient _client;

    public PushClientTests()
    {
        var storage = new Mock<IStorageInterop>();
        var identity = new MeshIdentityService(storage.Object, NullLogger<MeshIdentityService>.Instance);
        _me = identity.GetAsync().GetAwaiter().GetResult();
        var channels = new ChannelService(storage.Object, NullLogger<ChannelService>.Instance);
        var ids = new ConversationIds(channels, identity, new NodeService(NullLogger<NodeService>.Instance), new ChannelKeyring());
        _client = new PushClient(_services, ids);
        _services.Handle = (_, route, _) => route switch
        {
            ServicesRoutes.PushSubscribe => (200, new PushStatesResponse([], []), null),
            _ => (200, null, null),
        };
    }

    private static ChannelConfig Private(string name = "Private") => new(name, PrivatePsk);

    private Task RegisterAsync(params ChannelConfig[] channels) => _client.SubscribeAsync(new PushSubscriptionInfo("https://push/e", "p", "a"), channels, allDirects: true, mutedDirects: []);

    [Fact]
    public async Task Register_SendsACertificatePerChannel_ForThisIdentity_AndLeavesAKeylessOneOut()
    {
        await RegisterAsync(Private(), new ChannelConfig("Open", ""));

        var body = (PushRegistration)_services.To(ServicesRoutes.PushSubscribe).Single().Body!;
        var entry = Assert.Single(body.Channels); // the channel with no encryption proves nothing and is left out
        Assert.Equal(TestIds.Channel("Private", PrivatePsk), entry.Id);
        AssertCertifies(entry, "Private", PrivatePsk);
    }

    [Fact]
    public async Task Register_SendsACertificatePerChannel_AndNoChallenge()
    {
        await _client.SubscribeAsync(new PushSubscriptionInfo("https://push/e", "p", "a"), [Private("A"), Private("B")], allDirects: true, mutedDirects: []);

        var body = (PushRegistration)_services.To(ServicesRoutes.PushSubscribe).Single().Body!;
        Assert.Equal(["A", "B"], body.Channels.Select(c => KeyedConversationId.TryParse(c.Id, out var id) ? id.ChannelName : null));
        foreach (var (entry, name) in body.Channels.Zip(new[] { "A", "B" })) AssertCertifies(entry, name, PrivatePsk);
        Assert.NotEqual(body.Channels[0].Proof, body.Channels[1].Proof); // a certificate names the channel
        // Nothing was asked of the server first, and the record has no challenge field.
        Assert.Empty(_services.To(ServicesRoutes.AuthChallenge));
        Assert.DoesNotContain("challenge", System.Text.Encoding.UTF8.GetString(ServicesJson.Serialize(body)), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Subscribe_SendsAllDirects_AndTheMutedKeys()
    {
        var a = Convert.ToHexStringLower(TestIds.Identity(7).PublicKey);
        var b = Convert.ToHexStringLower(TestIds.Identity(9).PublicKey);
        await _client.SubscribeAsync(new PushSubscriptionInfo("https://push/e", "p", "a"), [Private()], allDirects: true, [a, b, a]);

        var body = (PushRegistration)_services.To(ServicesRoutes.PushSubscribe).Single().Body!;
        Assert.True(body.AllDirects);
        Assert.Equal([a, b], body.MutedDirects!);
        Assert.Equal("https://push/e", body.Endpoint);
    }

    [Fact]
    public async Task ACertificate_IsMadeOncePerChannel()
    {
        await RegisterAsync(Private());
        await RegisterAsync(Private());
        var proofs = _services.To(ServicesRoutes.PushSubscribe).Select(c => ((PushRegistration)c.Body!).Channels.Single().Proof).ToList();
        Assert.Equal(proofs[0], proofs[1]);
    }

    [Fact]
    public void ARegistration_HasNoRoomForAKeyOrAChallenge()
    {
        var fields = typeof(PushRegistration).GetProperties().Select(p => p.Name);
        Assert.DoesNotContain(fields, f => f.Contains("Psk") || f.Contains("Challenge") || f.Contains("Sealed"));
    }

    private void AssertCertifies(ConversationProof entry, string name, string psk)
    {
        Assert.True(KeyedConversationId.TryParse(entry.Id, out var id));
        Assert.True(id.TryGetChannelKey(out var channelKey));
        Assert.Equal(88, entry.Proof!.Length);
        Assert.True(ChannelSignature.VerifyMember(channelKey, _me.PublicKey, name, Convert.FromBase64String(entry.Proof)));
        Assert.Equal(Convert.ToHexStringLower(ChannelSigner.Derive(MeshCrypto.ExpandPsk(psk))!.PublicKey), id.KeyId);
    }
}
