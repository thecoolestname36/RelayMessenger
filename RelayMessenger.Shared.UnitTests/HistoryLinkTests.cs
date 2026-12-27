using Org.BouncyCastle.Math.EC.Rfc8032;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Shared.UnitTests;

/// <summary>What the key of a link signs (docs/history-link-plan.md): the channel and one identity, and nothing that any other signature says.</summary>
public sealed class HistoryLinkTests
{
    private static (byte[] Seed, string Id) Pair(byte fill)
    {
        var seed = Enumerable.Repeat(fill, 32).ToArray();
        var pub = new byte[32];
        Ed25519.GeneratePublicKey(seed, 0, pub, 0);
        return (seed, ChannelKeyId.FromPublicKey(pub));
    }

    private static byte[] Sign((byte[] Seed, string Id) key, byte[] message)
    {
        var signature = new byte[64];
        Ed25519.Sign(key.Seed, 0, Convert.FromHexString(key.Id), 0, message, 0, message.Length, signature, 0);
        return signature;
    }

    private static readonly byte[] Member = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void ASignature_IsGoodForOneLinkOneChannelAndOneMember()
    {
        var (link, other, channel, elsewhere) = (Pair(1), Pair(2), Pair(3), Pair(4));
        var signature = Sign(link, HistoryLink.Message(channel.Id, Member));
        Assert.True(HistoryLink.Verify(link.Id, channel.Id, Member, signature));
        Assert.False(HistoryLink.Verify(other.Id, channel.Id, Member, signature));
        Assert.False(HistoryLink.Verify(link.Id, elsewhere.Id, Member, signature));
        Assert.False(HistoryLink.Verify(link.Id, channel.Id, [.. Member.Reverse()], signature));
        signature[5] ^= 1;
        Assert.False(HistoryLink.Verify(link.Id, channel.Id, Member, signature));
    }

    [Fact]
    public void AMemberCertificate_IsNoLink()
    {
        var channel = Pair(3);
        Assert.False(HistoryLink.Verify(channel.Id, channel.Id, Member, Sign(channel, DirectChannel.MemberMessage(Member))));
        Assert.StartsWith(HistoryLink.Label, System.Text.Encoding.UTF8.GetString(HistoryLink.Message(channel.Id, Member)));
        Assert.Equal(HistoryLink.Label.Length + 64, HistoryLink.Message(channel.Id, Member).Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nonsense")]
    [InlineData(ChannelKeyId.Keyless)]
    public void WhatIsNoKey_IsRefused_AndNeverThrows(string? key)
    {
        var good = Pair(1);
        Assert.False(HistoryLink.Verify(key, good.Id, Member, new byte[64]));
        Assert.False(HistoryLink.Verify(good.Id, key, Member, new byte[64]));
        Assert.False(HistoryLink.Verify(good.Id, good.Id, Member[..31], new byte[64]));
        Assert.False(HistoryLink.Verify(good.Id, good.Id, Member, new byte[63]));
    }

    [Fact]
    public void AShareSaysWhoMadeTheLink_AndNothingAboutItsKey()
    {
        var json = ServicesJson.Serialize(new WebShare(5, "Brad", "BR"));
        Assert.Equal("{\"sentMs\":5,\"name\":\"Brad\",\"shortName\":\"BR\"}", System.Text.Encoding.UTF8.GetString(json));
        Assert.Equal(new WebShare(5, "Brad", "BR"), WebMessage.ReadShare(json));
        Assert.Null(WebMessage.ReadShare("{\"sentMs\":5}"u8));
        Assert.Null(WebMessage.ReadShare("nonsense"u8));
        Assert.Null(WebMessage.ReadShare(ServicesJson.Serialize(new WebShare(5, new string('x', 40), "BR"))));
    }
}
