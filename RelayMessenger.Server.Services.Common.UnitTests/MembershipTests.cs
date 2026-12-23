using RelayMessenger.Shared.Services;
using MembershipCache = RelayMessenger.Server.Services.Common.Membership.Membership;

namespace RelayMessenger.Server.Services.Common.UnitTests;

/// <summary>The cache of verified certificates (the rule itself is tested in Shared).</summary>
public class MembershipTests
{
    [Fact]
    public void TheCache_NeverTurnsARefusalIntoAPass()
    {
        var membership = new MembershipCache();
        var alice = new TestIdentity();
        var mallory = new TestIdentity();
        var hiking = new TestChannel("Hiking");

        Assert.True(membership.IsMember(alice.PublicKey, hiking.Id, hiking.Certificate(alice)));
        Assert.True(membership.IsMember(alice.PublicKey, hiking.Id, hiking.Certificate(alice))); // from the cache
        Assert.Equal(1, membership.CachedCount);

        // Nothing the pass covered carries over to another caller, certificate, channel or none at all.
        Assert.False(membership.IsMember(mallory.PublicKey, hiking.Id, hiking.Certificate(alice)));
        Assert.False(membership.IsMember(alice.PublicKey, hiking.Id, hiking.Certificate(mallory)));
        Assert.False(membership.IsMember(alice.PublicKey, hiking.Id, null));
        Assert.False(membership.IsMember(alice.PublicKey, new TestChannel("Camping").Id, hiking.Certificate(alice)));
        Assert.False(membership.IsMember(alice.PublicKey, KeyedConversationId.Channel("Other", hiking.Id.ChannelHash, hiking.Id.KeyId!), hiking.Certificate(alice)));
        Assert.Equal(1, membership.CachedCount); // a refusal is never kept

        var keyless = KeyedConversationId.Channel("Hiking", 0x42, ChannelKeyId.Keyless);
        Assert.False(membership.IsMember(alice.PublicKey, keyless, hiking.Certificate(alice)));
        Assert.False(membership.IsMember(alice.PublicKey[..16], hiking.Id, hiking.Certificate(alice)));
        Assert.False(membership.IsMember(alice.PublicKey, hiking.Id, hiking.Certificate(alice)[..80]));
    }

    /// <summary>A Direct side's id has no name, hash or key id of its own kind: a cache that went by those would take one channel for every other.</summary>
    [Fact]
    public void ACertificateOfOneDirectChannel_DoesNotPassForAnother_FromTheCache()
    {
        var membership = new MembershipCache();
        var alice = new TestIdentity();
        var hikers = new TestChannel("Hikers");
        var ridge = new TestChannel("Ridge");
        var certificate = hikers.DirectCertificate(alice);

        Assert.True(membership.IsMember(alice.PublicKey, hikers.DirectId, certificate));
        Assert.True(membership.IsMember(alice.PublicKey, hikers.DirectId, certificate)); // from the cache
        Assert.Equal(1, membership.CachedCount);

        Assert.False(membership.IsMember(alice.PublicKey, ridge.DirectId, certificate));
        Assert.False(membership.IsMember(alice.PublicKey, hikers.Id, certificate)); // nor for the channel's other side
        Assert.False(membership.IsMember(new TestIdentity().PublicKey, hikers.DirectId, certificate));
        Assert.Equal(1, membership.CachedCount);

        Assert.True(membership.IsMember(alice.PublicKey, hikers.Id, hikers.Certificate(alice)));
        Assert.Equal(2, membership.CachedCount);
    }

    [Fact]
    public void TheBroadcastSideOfAChannelWithNoKey_TakesAnybody_AndNothingIsCached()
    {
        var membership = new MembershipCache();
        var open = RelayMessenger.Client.Services.Mesh.ChannelSigner.ConversationId("Open", []);
        Assert.True(open.IsKeyless);
        Assert.True(membership.IsMember(new TestIdentity().PublicKey, open, null));
        Assert.Equal(0, membership.CachedCount);
    }

    [Fact]
    public void TheCache_IsBounded()
    {
        var membership = new MembershipCache();
        var alice = new TestIdentity();
        var first = new TestChannel("First");
        Assert.True(membership.IsMember(alice.PublicKey, first.Id, first.Certificate(alice)));
        for (var i = 0; i < MembershipCache.CacheCapacity + 10; i++)
        {
            var channel = new TestChannel("Chan" + i);
            Assert.True(membership.IsMember(alice.PublicKey, channel.Id, channel.Certificate(alice)));
        }
        Assert.Equal(MembershipCache.CacheCapacity, membership.CachedCount);

        // The oldest entry was dropped, and is still a member: it is verified again.
        Assert.True(membership.IsMember(alice.PublicKey, first.Id, first.Certificate(alice)));
        Assert.Equal(MembershipCache.CacheCapacity, membership.CachedCount);
    }

    [Fact]
    public void ADm_NeedsNoCertificate_AndNothingIsCached()
    {
        var membership = new MembershipCache();
        var alice = new TestIdentity();
        var bob = new TestIdentity();
        var dm = KeyedConversationId.Direct(alice.PublicKey, bob.PublicKey);
        Assert.True(membership.IsMember(alice.PublicKey, dm, null));
        Assert.True(membership.IsMember(bob.PublicKey, dm, null));
        Assert.False(membership.IsMember(new TestIdentity().PublicKey, dm, null));
        Assert.Equal(0, membership.CachedCount);
    }
}
