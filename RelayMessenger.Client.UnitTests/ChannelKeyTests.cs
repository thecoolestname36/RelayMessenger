using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class ChannelKeyTests
{
    /// <summary>The published key is public however it is written; judged by its length, the typed-out form sent exact positions to a channel anyone reads.</summary>
    [Theory]
    [InlineData(null, ChannelKeyKind.None, "No encryption")]
    [InlineData("", ChannelKeyKind.None, "No encryption")]
    [InlineData("AA==", ChannelKeyKind.None, "No encryption")]                         // 0x00: no encryption
    [InlineData("AQ==", ChannelKeyKind.Public, "Default key")]
    [InlineData("1PG7OiApB1nwvP+rz05pAQ==", ChannelKeyKind.Public, "Default key")]     // the same, typed out
    [InlineData("Ag==", ChannelKeyKind.Public, "Simple key")]
    [InlineData("1PG7OiApB1nwvP+rz05pAg==", ChannelKeyKind.Public, "Simple key")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAQ==", ChannelKeyKind.Secret, "AES-128 key")]
    [InlineData("nope!", ChannelKeyKind.Invalid, "Invalid key")]
    public void AKeyIsJudgedByWhatItEncryptsWith(string? psk, ChannelKeyKind kind, string text)
    {
        Assert.Equal(kind, ChannelKey.KindOf(psk));
        Assert.Equal(text, ChannelKey.Describe(psk));
        Assert.Equal(kind != ChannelKeyKind.Secret, PositionPrecision.UsesPublicKey(psk));
        Assert.Equal(kind == ChannelKeyKind.Public, HistoryNotice.IsDefaultKey(psk));
    }

    [Fact]
    public void TheTypedOutDefaultKey_IsTheDefaultKey()
        => Assert.Equal("1PG7OiApB1nwvP+rz05pAQ==", Convert.ToBase64String(MeshCrypto.DefaultPsk));

    [Fact]
    public void AnExactPosition_NeverGoesOutUnderAPublishedKey()
        => Assert.Equal(PositionPrecision.MaxPublicKeyBits, PositionPrecision.WireBits(new ChannelConfig("Hike", "1PG7OiApB1nwvP+rz05pAQ==", PositionPrecision.Precise, BroadcastPosition: true)));
}
