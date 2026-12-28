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
    public void ARadioBefore28_IsFoundByTheNumberItHas_NotByTheOneOfItsKey()
    {
        var key = TestIds.Identity(5).PublicKey;
        const uint radio = 0x00002601; // from its hardware address
        _nodes.UpdateUser(new MeshUser(radio, "Old", "OLD", key, "X", DateTime.UtcNow));
        var id = _ids.For(ConversationKey.ForDirect(radio))!;
        Assert.Equal(ConversationKey.ForDirect(radio), _ids.KeyOf(id));

        // Updated to 2.8 it announces itself under the number of its key, and the conversation is that node's.
        var updated = TestIds.Identity(5).NodeNum;
        _nodes.UpdateUser(new MeshUser(updated, "Old", "OLD", key, "X", DateTime.UtcNow.AddMinutes(1)));
        Assert.Equal(ConversationKey.ForDirect(updated), _ids.KeyOf(id));
        Assert.Equal(TestIds.Identity(6).NodeNum, _nodes.NodeOf(TestIds.Identity(6).PublicKey)); // nobody on record
    }

    /// <summary>The server takes the asker's word that two sides are one channel. An admin's device checks where it can.</summary>
    [Fact]
    public async Task TwoSides_AreComparedWhereThisDeviceCanTell()
    {
        var (own, other) = (Convert.ToBase64String(Enumerable.Repeat((byte)5, 32).ToArray()), Convert.ToBase64String(Enumerable.Repeat((byte)6, 32).ToArray()));
        await _channels.SaveAsync([.. _channels.Configs, new ChannelConfig("Hikers", own)]);
        KeyedConversationId Direct(string name, string psk) => _ids.DirectSide(new ChannelConfig(name, psk))!;
        KeyedConversationId OnAir(string name, string psk) => _ids.Channel(new ChannelConfig(name, psk))!;

        Assert.Equal(ChannelSides.Same, _ids.Compare([Direct("Hikers", own), OnAir("Hikers", own)]));
        Assert.Equal(ChannelSides.Same, _ids.Compare([Direct("Elsewhere", other)])); // one side: nothing to compare
        // One side with what the asker says of the other: checked where this device has the channel, and by nobody else.
        var hikers = _ids.ThumbprintOf(new ChannelConfig("Hikers", own))!;
        Assert.Equal(ChannelThumbprint.Of(OnAir("Hikers", own)), hikers);
        Assert.Equal(ChannelSides.Same, _ids.Compare([Direct("Hikers", own)], hikers));
        Assert.Equal(ChannelSides.Different, _ids.Compare([Direct("Hikers", own)], _ids.ThumbprintOf(new ChannelConfig("Hikers", other))));
        Assert.Equal(ChannelSides.Same, _ids.Compare([Direct("Elsewhere", other)], hikers));
        // Somebody's own channel, put together with one this device has, or that everybody can make.
        Assert.Equal(ChannelSides.Different, _ids.Compare([Direct("Mallory", other), OnAir("Hikers", own)]));
        Assert.Equal(ChannelSides.Different, _ids.Compare([Direct("Hikers", own), OnAir("Mallory", other)]));
        foreach (var open in new[] { "AQ==", "Ag==", "" })
        {
            Assert.Equal(ChannelSides.Same, _ids.Compare([Direct("Ridge", open), OnAir("Ridge", open)]));
            Assert.Equal(ChannelSides.Different, _ids.Compare([Direct("Mallory", other), OnAir("Ridge", open)]));
        }
        // Two channels nobody here has.
        Assert.Equal(ChannelSides.Unknown, _ids.Compare([Direct("Mallory", other), OnAir("Elsewhere", other)]));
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
    public void ADmWithoutTheOtherKey_HasNoId()
    {
        var stranger = TestIds.Identity(4).NodeNum; // we have the node's number, never its key
        Assert.Null(_ids.Direct(stranger));
        Assert.Null(_ids.For(ConversationKey.ForDirect(stranger)));
        Assert.Empty(_ids.SidesOf(ConversationKey.ForDirect(stranger)));
        Assert.Null(_ids.ProofOf("dm:00000001:00000002")); // a DM by node numbers is no conversation
    }

    [Fact]
    public async Task AChannel_HasItsDirectSide_AndItsBroadcastSideOnlyOnceItWasOnTheAir()
    {
        var own = Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray());
        await _channels.EnsureLoadedAsync();
        await _channels.SaveAsync([new ChannelConfig("Hikers", own), new ChannelConfig("Open", "AQ=="), new ChannelConfig("Bare", "")]);
        // A public key, or none: anybody can have the channel, so its name is no secret and what radios write there counts from the start.
        Assert.Equal([TestIds.DirectSide("Open", "AQ=="), TestIds.Channel("Open", "AQ==")], _ids.SidesOf(ConversationKey.ForChannel("Open")).Select(i => i.ToString()));
        Assert.Equal(2, _ids.SidesOf(ConversationKey.ForChannel("Bare")).Count);

        var key = ConversationKey.ForChannel("Hikers");
        var direct = TestIds.DirectSide("Hikers", own);
        var broadcast = TestIds.Channel("Hikers", own);
        Assert.Equal(direct, _ids.For(key)!.ToString());
        Assert.Equal([direct], _ids.SidesOf(key).Select(i => i.ToString()));

        var heard = false;
        var listening = new ConversationIds(_channels, _identity, _nodes, new ChannelKeyring(), _ => heard);
        Assert.Single(listening.SidesOf(key));
        heard = true; // a Broadcast message was seen
        Assert.Equal([direct, broadcast], listening.SidesOf(key).Select(i => i.ToString()));

        await _channels.SetNumberAsync("Hikers", 2); // a number: it may broadcast
        Assert.Equal([direct, broadcast], _ids.SidesOf(key).Select(i => i.ToString()));
        Assert.All(_ids.SidesOf(key), side => Assert.Equal(key, _ids.KeyOf(side)));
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
        var config = _channels.Configs[0];
        var id = _ids.Channel(config)!;
        var key = ChannelSigner.Derive(channel.Key)!;
        Assert.Equal(key.KeyId, id.KeyId);
        Assert.Equal(ChannelSigner.ConversationId(channel.Name, channel.Key), id);

        var first = _ids.CertificateOf(config)!;
        Assert.Same(first, _ids.CertificateOf(config)); // kept in memory, never made again
        Assert.True(ChannelSignature.VerifyMember(key.PublicKey, Me.PublicKey, channel.Name, Convert.FromBase64String(first)));
        var proof = _ids.ProofOf(id)!;
        Assert.Equal((id.ToString(), first), (proof.Id, proof.Proof));
    }

    [Fact]
    public async Task ADmsProof_HasNoCertificate_AKeylessBroadcastSideNeitherButItsDirectSideHasOne()
    {
        var dm = _ids.Direct(TestIds.Learn(_nodes, 3))!;
        Assert.Null(_ids.ProofOf(dm)!.Proof);

        await _channels.SaveAsync([new ChannelConfig("Open", "").OnAir()]);
        var sides = _ids.SidesOf(ConversationKey.ForChannel("Open"));
        var certificate = Convert.FromBase64String(_ids.ProofOf(sides[0])!.Proof!);
        Assert.True(DirectChannel.VerifyMember(sides[0].ChannelId!, Me.PublicKey, certificate));
        Assert.True(sides[1].IsKeyless);
        Assert.Equal(new ConversationProof(sides[1].ToString()), _ids.ProofOf(sides[1]));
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
