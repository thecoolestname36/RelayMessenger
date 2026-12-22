using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>How the app names a conversation for Relay Services and proves it is in it (docs/no-server-keys-plan.md §2.1, §2.10).</summary>
public class ConversationIdsTests
{
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly MeshIdentityService _identity;
    private readonly ChannelService _channels;
    private readonly NodeService _nodes = new(NullLogger<NodeService>.Instance);
    private readonly ConversationIds _ids;
    private MeshIdentity Me => _identity.Current!;

    public ConversationIdsTests()
    {
        _identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        _identity.GetAsync().GetAwaiter().GetResult();
        _channels = TestChannels.WithLongFast(_storage.Object);
        _ids = new ConversationIds(_channels, _identity, _nodes, new ChannelKeyring());
    }

    [Fact]
    public void ADmsId_IsItsTwoPublicKeys()
    {
        var peer = TestIds.Learn(_nodes, 3);
        var id = _ids.Direct(peer)!;

        var keys = new[] { Convert.ToHexStringLower(Me.PublicKey), Convert.ToHexStringLower(TestIds.Identity(3).PublicKey) }.Order(StringComparer.Ordinal).ToArray();
        Assert.Equal($"dm:{keys[0]}:{keys[1]}", id.ToString());
        Assert.True(id.IncludesKey(Me.PublicKey));
        Assert.Equal(TestIds.Identity(3).PublicKey, id.PeerOf(Me.PublicKey));
        Assert.Equal(peer, _ids.PeerNodeOf(id));
        Assert.Equal(id, _ids.For(ConversationKey.ForDirect(peer)));
    }

    [Fact]
    public async Task ADmWithoutTheOtherKey_HasNoId_NoHistory_NoNotifications()
    {
        var stranger = TestIds.Identity(4).NodeNum; // we have the node's number, never its key
        Assert.Null(_ids.Direct(stranger));
        Assert.Null(_ids.For(ConversationKey.ForDirect(stranger)));

        var services = new FakeRelayServices { Access = ServicesAccess.Approved };
        var history = new RelayHistoryService(services, new Mock<IMqttService>().Object, _channels, _identity, _ids, _storage.Object, NullLogger<RelayHistoryService>.Instance);
        Assert.Equal("no-conversation", (await history.AddLeaseAsync(ConversationKey.ForDirect(stranger))).Error); // no history
        Assert.Equal("no-conversation", (await history.RequestAccessAsync(ConversationKey.ForDirect(stranger))).Error);
        Assert.Null(history.ConversationIdFor(ConversationKey.ForDirect(stranger)));
        Assert.Empty(services.Calls); // and nothing was asked of the server: no notification can be enabled either, there is no id to name
        Assert.Null(_ids.ProofOf("dm:00000001:00000002")); // a DM by node numbers is no conversation
    }

    [Fact]
    public void TwoKeysWithOneNodeNumber_HaveNoDm()
    {
        // The mesh cannot address such a DM; the id refuses it rather than naming two nodes as one.
        Assert.Throws<ArgumentException>(() => KeyedConversationId.Direct(Me.PublicKey, Me.PublicKey));
        Assert.Null(_ids.Direct(Me.NodeNum));
    }

    [Fact]
    public void AChannelsId_ComesFromItsSigningKey_AndItsCertificateIsMadeOnce()
    {
        var channel = _channels.Channels[0];
        var id = _ids.Channel(channel)!;
        var key = ChannelSigner.Derive(channel.Key)!;
        Assert.Equal(key.KeyId, id.KeyId);
        Assert.Equal(ChannelSigner.ConversationId(channel.Name, channel.Key), id);

        var first = _ids.CertificateOf(channel)!;
        Assert.Same(first, _ids.CertificateOf(channel)); // kept in memory, never made again
        Assert.True(ChannelSignature.VerifyMember(key.PublicKey, Me.PublicKey, channel.Name, Convert.FromBase64String(first)));
        var proof = _ids.ProofOf(id)!;
        Assert.Equal((id.ToString(), first), (proof.Id, proof.Proof));
    }

    [Fact]
    public void ADmsProof_HasNoCertificate_AndAKeylessChannelHasNoProof()
    {
        var dm = _ids.Direct(TestIds.Learn(_nodes, 3))!;
        Assert.Null(_ids.ProofOf(dm)!.Proof);

        var open = new ChannelConfig("Open", "");
        Assert.True(_ids.Channel(open)!.IsKeyless);
        Assert.Null(_ids.CertificateOf(open));
        Assert.Null(_ids.ProofOf(_ids.Channel(open)!));
    }

    [Fact]
    public void ACertificate_IsMadeAgain_ForAnotherIdentity_AndNeverFromAnotherChannel()
    {
        var keyring = new ChannelKeyring();
        var psk = MeshCrypto.ExpandPsk("AQ==");
        var a = keyring.CertificateOf("LongFast", psk, TestIds.Identity(1).PublicKey);
        var b = keyring.CertificateOf("LongFast", psk, TestIds.Identity(2).PublicKey);
        Assert.NotEqual(a, b);
        Assert.NotEqual(a, keyring.CertificateOf("Other", psk, TestIds.Identity(1).PublicKey));
        Assert.Equal(a, keyring.CertificateOf("LongFast", psk, TestIds.Identity(1).PublicKey));
    }
}
