using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Shared.UnitTests;

/// <summary>
/// The channel's signing key, its signatures and the public table (docs/no-server-keys-plan.md §2.3). The pinned values were
/// computed independently with Node's crypto (<c>crypto.hkdfSync('sha256', psk, '', 'relaymessenger/channel-sign/v1', 32)</c>,
/// then <c>crypto.sign(null, message, ed25519 key from that seed)</c>); Ed25519 signatures are deterministic (RFC 8032), so
/// both implementations must give the same bytes.
/// </summary>
public class ChannelSignatureTests
{
    internal const string DefaultKey = "d4f1bb3a20290759f0bcffabcf4e6901"; // what AQ== expands to
    internal const string Psk16 = "000102030405060708090a0b0c0d0e0f";
    internal const string Psk32 = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20";
    internal static readonly byte[] Sender = Convert.FromHexString("a0a1a2a3a4a5a6a7a8a9aaabacadaeafb0b1b2b3b4b5b6b7b8b9babbbcbdbebf");
    private const uint PacketId = 0x12345678;

    [Theory]
    [InlineData(DefaultKey, "LongFast",
        "49880e7f51b500783abf9bccf5d5d7e162d0b717b3f684efd522d1fd0d09a2fd",
        "8c81ab4e150da34105620efb3c1c8e44c8808f4bc85d289e07dd2fdc79d1d9f3",
        "AmcRb9P4TZQgSr2dA2xmGSgmmDrfjz63ePycQ9rpbqi9/bKqAwTIfEdUxPaFpVxgj5GxGwKjtHb61u80CSacAQ==",
        "sdcpslNv8U5YV2fOBrKV0sRLPBoKI85pdGM4KrPfxBS4GfNs8P21GOapL/icmmVPwLHaNBZncQVR3EzVA7zLCg==")]
    [InlineData(Psk16, "Test",
        "862aeb0d28dfedbcafab3d1ae51c8d48e16f3e850cd0d871f72f156494af2a7b",
        "59a489fd5a96185b1690d2ffa411ac2f05993aaeb26f80740278045980838fe4",
        "QPbwtW+TS8Ox2JlBBKKEIGLbwAVu1PlVTT1rskDn8uVCEyc+iRkKuicryHlIihrGubUQ+bavX2xKojQ/Wr+aDQ==",
        "7VtgBG/TUFmfEST6LFpPs+9VbeA/QTg8nm/lAab6H/O5m8++E74ddr38mJSyCFa1h822Hf5nldshCx0TfOZzDw==")]
    [InlineData(Psk32, "Café:1",
        "2537dd110debad46d51f47dd39cdd8824bc9b2f3c7d6bb718decdd4f6b3dc0ac",
        "a0b007c09545b8683426c13d3883b0c3dcc50d739d71ebf8c84586756aa1bdb8",
        "P2wZJNhConU32MV0limdnbsdnZgAtvxSzbL6WqzLm3ktdkR74jiQgw9YZCi/3bEzTsuA7jmPITjqhJHKdVU+Dg==",
        "qUdFnxaYwKSgbeEgII9UFCEgzNgSccZNZiKjbU9MxE61wU9KTaUBRzZsy1OisUEoMBBCtBDuqY5Zqi50UJDiAA==")]
    public void PinnedVectors_SeedPublicKeyTextSignatureAndCertificate(string psk, string name, string seed, string publicKey, string text, string member)
    {
        var key = ChannelSigner.Derive(Convert.FromHexString(psk))!;
        Assert.Equal(seed, Convert.ToHexStringLower(key.PrivateKey));
        Assert.Equal(publicKey, Convert.ToHexStringLower(key.PublicKey));
        Assert.Equal(publicKey, key.KeyId);
        Assert.Equal(text, Convert.ToBase64String(ChannelSigner.SignText(key, Sender, PacketId, name)));
        Assert.Equal(member, Convert.ToBase64String(ChannelSigner.SignMember(key, Sender, name)));
        Assert.Equal(ChannelSignature.Base64Length, text.Length);
    }

    [Fact]
    public void TheDefaultKeysConversationId_IsHash8AndItsPublicKey()
    {
        var id = ChannelSigner.ConversationId("LongFast", Convert.FromHexString(DefaultKey));
        Assert.Equal("ch:8:8c81ab4e150da34105620efb3c1c8e44c8808f4bc85d289e07dd2fdc79d1d9f3:LongFast", id.ToString());
        Assert.False(id.IsKeyless);
        Assert.True(id.TryGetChannelKey(out var key));
        Assert.Equal(ChannelSigner.Derive(Convert.FromHexString(DefaultKey))!.PublicKey, key);
    }

    [Fact]
    public void SignThenVerify_AndAnythingElseFails()
    {
        var key = ChannelSigner.Derive(Convert.FromHexString(Psk16))!;
        var other = Sender.ToArray();
        other[0] ^= 1;
        var text = ChannelSigner.SignText(key, Sender, PacketId, "Test");
        Assert.True(ChannelSignature.VerifyText(key.PublicKey, Sender, PacketId, "Test", text));
        Assert.False(ChannelSignature.VerifyText(key.PublicKey, other, PacketId, "Test", text)); // another sender
        Assert.False(ChannelSignature.VerifyText(key.PublicKey, Sender, PacketId + 1, "Test", text)); // another packet
        Assert.False(ChannelSignature.VerifyText(key.PublicKey, Sender, PacketId, "Test2", text)); // another name
        Assert.False(ChannelSignature.VerifyText(ChannelSigner.Derive(Convert.FromHexString(Psk32))!.PublicKey, Sender, PacketId, "Test", text)); // another channel key
        Assert.False(ChannelSignature.VerifyMember(key.PublicKey, Sender, "Test", text)); // a text signature is no certificate

        var member = ChannelSigner.SignMember(key, Sender, "Test");
        Assert.True(ChannelSignature.VerifyMember(key.PublicKey, Sender, "Test", member));
        Assert.False(ChannelSignature.VerifyMember(key.PublicKey, other, "Test", member)); // another member
        Assert.False(ChannelSignature.VerifyMember(key.PublicKey, Sender, "test", member)); // another name
        Assert.False(ChannelSignature.VerifyText(key.PublicKey, Sender, PacketId, "Test", member));

        var changed = text.ToArray();
        changed[10] ^= 1;
        Assert.False(ChannelSignature.VerifyText(key.PublicKey, Sender, PacketId, "Test", changed));
    }

    [Fact]
    public void TheChecks_NeverThrowForBadInput()
    {
        var key = ChannelSigner.Derive(Convert.FromHexString(Psk16))!;
        var text = ChannelSigner.SignText(key, Sender, PacketId, "Test");
        Assert.False(ChannelSignature.VerifyText([], Sender, PacketId, "Test", text));
        Assert.False(ChannelSignature.VerifyText(key.PublicKey, Sender.AsSpan(1), PacketId, "Test", text));
        Assert.False(ChannelSignature.VerifyText(key.PublicKey, Sender, PacketId, null, text));
        Assert.False(ChannelSignature.VerifyText(key.PublicKey, Sender, PacketId, "Test", text.AsSpan(1)));
        Assert.False(ChannelSignature.VerifyMember(key.PublicKey, [], "Test", text));
        Assert.False(ChannelSignature.VerifyMember(new byte[32], Sender, "Test", new byte[64]));
        Assert.False(ChannelSignature.TryDecode(null, out _));
        Assert.False(ChannelSignature.TryDecode("not base64", out _));
        Assert.False(ChannelSignature.TryDecode(Convert.ToBase64String(new byte[63]), out _));
        Assert.True(ChannelSignature.TryDecode(Convert.ToBase64String(text), out var decoded));
        Assert.Equal(text, decoded);
    }

    [Fact]
    public void AKeylessPsk_HasNoKey_AndTheKeylessId()
    {
        Assert.Null(ChannelSigner.Derive([]));
        var id = ChannelSigner.ConversationId("Open", []);
        Assert.True(id.IsKeyless);
        Assert.Equal(ChannelKeyId.Keyless, id.KeyId);
        Assert.Equal(52, id.ChannelHash); // xor("Open")
        Assert.False(id.TryGetChannelKey(out _));
    }

    [Fact]
    public void SixtyFourZeros_AndALowOrderKey_AreNotValid()
    {
        Assert.False(ChannelSignature.IsValidPublicKey(new byte[32]));
        var identity = new byte[32];
        identity[0] = 1; // the neutral point (0, 1): order 1
        Assert.False(ChannelSignature.IsValidPublicKey(identity));
        var orderEight = Convert.FromHexString("c7176a703d4dd84fba3c0b760d10670f2a2053fa2c39ccc64ec7fd7792ac037a");
        Assert.False(ChannelSignature.IsValidPublicKey(orderEight));
        Assert.False(ChannelKeyId.TryGetPublicKey(ChannelKeyId.Keyless, out _));
        Assert.False(ChannelKeyId.TryGetPublicKey(Convert.ToHexStringLower(identity), out _));
        Assert.True(ChannelKeyId.IsValid(Convert.ToHexStringLower(identity))); // the text is well formed; the key is not
        Assert.True(ChannelSignature.IsValidPublicKey(ChannelSigner.Derive(Convert.FromHexString(Psk16))!.PublicKey));
    }

    [Fact]
    public void ThePublicTable_IsTheDefaultKeysPublicHalves()
    {
        Assert.Equal(256, PublicChannelKeys.KeyIds.Count);
        for (var last = 0; last < 256; last++)
        {
            var psk = Convert.FromHexString(DefaultKey);
            psk[^1] = (byte)last;
            var key = ChannelSigner.Derive(psk)!;
            Assert.Equal(key.KeyId, PublicChannelKeys.KeyIds[last]);
            Assert.True(PublicChannelKeys.Contains(key.PublicKey));
            Assert.True(PublicChannelKeys.Contains(key.KeyId));
        }
        Assert.False(PublicChannelKeys.Contains(ChannelSigner.Derive(Convert.FromHexString(Psk16))!.PublicKey));
        Assert.False(PublicChannelKeys.Contains(ChannelKeyId.Keyless));
        Assert.False(PublicChannelKeys.Contains((string?)null));
    }

    [Fact]
    public void AppHeaders_NamesAndLongestValues()
    {
        Assert.All(new[] { AppHeaders.Kind, AppHeaders.Channel, AppHeaders.Signature, AppHeaders.To }, n => Assert.True(AppHeaders.IsAppOwned(n)));
        Assert.Equal(16, AppHeaders.MaxLengthOf(AppHeaders.Kind));
        Assert.Equal(64, AppHeaders.MaxLengthOf(AppHeaders.Channel));
        Assert.Equal(88, AppHeaders.MaxLengthOf(AppHeaders.Signature));
        Assert.Equal(64, AppHeaders.MaxLengthOf(AppHeaders.To));
        Assert.Null(AppHeaders.MaxLengthOf("app-other"));
        Assert.False(AppHeaders.IsAppOwned(RelayProperties.Source));
        Assert.Equal("text", AppHeaders.KindText);
    }
}
