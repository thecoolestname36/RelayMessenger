using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Shared.UnitTests;

/// <summary>The Relay Services contract (docs/relay-services-plan.md, wave 0): ids, sealing, proofs, JSON, routes.</summary>
public class ChannelKeyIdTests
{
    private static readonly byte[] LongFastKey = Convert.FromHexString("d4f1bb3a20290759f0bcffabcf4e6901");

    // Expected values computed independently with Python (hashlib.sha256(struct.pack('>i', len(name)) + name + psk)
    // .hexdigest()[:16]), the construction of Meshtastic Android's ChannelIdentity.token
    // (core/model/.../ChannelSetReplacement.kt: Buffer().writeInt(nameBytes.size).write(nameBytes).write(psk).sha256().hex().substring(0, 16)).
    [Theory]
    [InlineData("LongFast", "d4f1bb3a20290759f0bcffabcf4e6901", "93930c0a29ca50c3")]
    [InlineData("Test", "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20", "92ddc82a729cf6ef")]
    [InlineData("Open", "", "df0e74c3f6bd877a")]
    [InlineData("Café:1", "000102030405060708090a0b0c0d0e0f", "ff3e0367f25c07f9")]
    public void Compute_MatchesAndroidChannelIdentityToken(string name, string pskHex, string expected)
        => Assert.Equal(expected, ChannelKeyId.Compute(name, Convert.FromHexString(pskHex)));

    [Fact]
    public void NameLengthPrefix_KeepsSplitsApart()
    {
        Assert.Equal("3dc693fb05f87048", ChannelKeyId.Compute("ab", "c"u8));
        Assert.Equal("f9c4a2ab4de81ade", ChannelKeyId.Compute("a", "bc"u8));
    }

    [Fact]
    public void Keyless_IsTheEmptyKey() => Assert.Equal(ChannelKeyId.Compute("Open", []), ChannelKeyId.Keyless("Open"));

    [Theory]
    [InlineData("93930c0a29ca50c3", true)]
    [InlineData("93930C0A29CA50C3", false)]
    [InlineData("93930c0a29ca50c", false)]
    [InlineData("93930c0a29ca50c3a", false)]
    [InlineData("93930c0a29ca50cg", false)]
    [InlineData(null, false)]
    public void IsValid(string? keyId, bool valid) => Assert.Equal(valid, ChannelKeyId.IsValid(keyId));

    [Fact]
    public void ForChannel_HashIsTheFirmwareHash()
    {
        var id = KeyedConversationId.ForChannel("LongFast", LongFastKey);
        Assert.Equal(8, id.ChannelHash); // LongFast on the default key: the well-known hash 8
        Assert.Equal("ch:8:93930c0a29ca50c3:LongFast", id.ToString());
        Assert.False(id.IsKeyless);
    }

    [Fact]
    public void ForChannel_WithoutAKey_IsKeyless_AndHashesTheNameOnly()
    {
        var id = KeyedConversationId.ForChannel("Open", []);
        Assert.True(id.IsKeyless);
        Assert.Equal(52, id.ChannelHash); // xor("Open")
    }
}

public class KeyedConversationIdTests
{
    [Theory]
    [InlineData("ch:8:93930c0a29ca50c3:LongFast")]
    [InlineData("ch:0:93930c0a29ca50c3:a:b:c")]
    [InlineData("ch:255:0000000000000000:x")]
    [InlineData("dm:0000000a:0000000b")]
    public void RoundTrips(string text)
    {
        Assert.True(KeyedConversationId.TryParse(text, out var id));
        Assert.Equal(text, id.ToString());
    }

    [Fact]
    public void NameWithColons_IsParsedLast()
    {
        Assert.True(KeyedConversationId.TryParse("ch:12:0123456789abcdef:a:b", out var id));
        Assert.Equal("a:b", id.ChannelName);
        Assert.Equal("0123456789abcdef", id.KeyId);
        Assert.Equal((byte)12, id.ChannelHash);
    }

    [Theory]
    [InlineData("ch:8:LongFast")] // the old storage form: no key id
    [InlineData("ch:8:93930C0A29CA50C3:LongFast")]
    [InlineData("ch:08:93930c0a29ca50c3:LongFast")]
    [InlineData("ch:256:93930c0a29ca50c3:LongFast")]
    [InlineData("ch:-1:93930c0a29ca50c3:LongFast")]
    [InlineData("ch:8:93930c0a29ca50c3:")]
    [InlineData("ch:8:93930c0a29ca50c3:bad\nname")]
    [InlineData("dm:0000000b:0000000a")]
    [InlineData("xx:8:93930c0a29ca50c3:LongFast")]
    [InlineData("")]
    [InlineData(null)]
    public void Rejects(string? text) => Assert.False(KeyedConversationId.TryParse(text, out _));

    [Fact]
    public void LongestName_FitsIn56Characters_AndOver64IsRefused()
    {
        var name = new string('n', ConversationId.MaxChannelNameLength);
        var id = KeyedConversationId.Channel(name, 255, "0123456789abcdef");
        Assert.Equal(56, id.ToString().Length);
        Assert.True(KeyedConversationId.TryParse(id.ToString(), out _));
        Assert.False(KeyedConversationId.TryParse("ch:1:0123456789abcdef:" + new string('n', 43), out _));
    }

    [Fact]
    public void Bucket_IsTheStorageKey_SharedByEveryKeyOfOneNameAndHash()
    {
        var a = KeyedConversationId.Channel("Chat", 3, "0000000000000001");
        var b = KeyedConversationId.Channel("Chat", 3, "0000000000000002");
        Assert.NotEqual(a, b);
        Assert.Equal(a.Bucket, b.Bucket);
        Assert.Equal("ch:3:Chat", a.Bucket.ToString());
    }

    [Fact]
    public void Direct_IsOrderFree_AndIncludesItsNodes()
    {
        var id = KeyedConversationId.Direct(0xb, 0xa);
        Assert.Equal(KeyedConversationId.Direct(0xa, 0xb), id);
        Assert.True(id.IsDirect);
        Assert.Null(id.KeyId);
        Assert.True(id.Includes(0xa));
        Assert.False(id.Includes(0xc));
        Assert.False(id.IsKeyless);
    }

    [Fact]
    public void Channel_RefusesABadKeyId() => Assert.Throws<ArgumentException>(() => KeyedConversationId.Channel("x", 1, "nope"));
}

public class SealedPskTests
{
    private static (byte[] Priv, byte[] Pub) NewIdentity()
    {
        var gen = new X25519KeyPairGenerator();
        gen.Init(new X25519KeyGenerationParameters(new SecureRandom()));
        var pair = gen.GenerateKeyPair();
        return (((X25519PrivateKeyParameters)pair.Private).GetEncoded(), ((X25519PublicKeyParameters)pair.Public).GetEncoded());
    }

    private const string Conversation = "ch:8:93930c0a29ca50c3:LongFast";
    private static readonly byte[] Psk = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(32)]
    public void SealThenOpen_GivesThePsk(int length)
    {
        var (oneTime, challenge) = RelayIdentityProof.CreateChallenge();
        var uploader = NewIdentity().Pub;
        var psk = Psk[..length];
        var (client, box) = SealedPsk.Seal(challenge, Conversation, uploader, psk);
        Assert.Equal(SealedPsk.NonceLength + length + SealedPsk.TagLength, box.Length);
        Assert.Equal(psk, SealedPsk.Open(oneTime, challenge, Conversation, uploader, client, box));
    }

    [Fact]
    public void Seal_UsesAFreshPairAndNonceEveryTime()
    {
        var (_, challenge) = RelayIdentityProof.CreateChallenge();
        var uploader = NewIdentity().Pub;
        var first = SealedPsk.Seal(challenge, Conversation, uploader, Psk);
        var second = SealedPsk.Seal(challenge, Conversation, uploader, Psk);
        Assert.NotEqual(first.ClientPublicKey, second.ClientPublicKey);
        Assert.NotEqual(first.Box[..SealedPsk.NonceLength], second.Box[..SealedPsk.NonceLength]);
    }

    [Fact]
    public void Open_IsBoundToConversationUploaderAndChallenge()
    {
        var (oneTime, challenge) = RelayIdentityProof.CreateChallenge();
        var uploader = NewIdentity().Pub;
        var (client, box) = SealedPsk.Seal(challenge, Conversation, uploader, Psk);

        Assert.Null(SealedPsk.Open(oneTime, challenge, "ch:8:93930c0a29ca50c3:Other", uploader, client, box));
        Assert.Null(SealedPsk.Open(oneTime, challenge, Conversation, NewIdentity().Pub, client, box));
        var (otherOneTime, otherChallenge) = RelayIdentityProof.CreateChallenge();
        Assert.Null(SealedPsk.Open(otherOneTime, otherChallenge, Conversation, uploader, client, box));
        var tampered = (byte[])box.Clone();
        tampered[^1] ^= 1;
        Assert.Null(SealedPsk.Open(oneTime, challenge, Conversation, uploader, client, tampered));
    }

    [Fact]
    public void Open_NeverThrowsForBadInput()
    {
        var (oneTime, challenge) = RelayIdentityProof.CreateChallenge();
        var uploader = NewIdentity().Pub;
        Assert.Null(SealedPsk.Open(oneTime, challenge, Conversation, uploader, new byte[32], new byte[40])); // low-order client key
        Assert.Null(SealedPsk.Open(oneTime, challenge, Conversation, uploader, new byte[31], new byte[40]));
        Assert.Null(SealedPsk.Open(oneTime, challenge, Conversation, uploader, NewIdentity().Pub, new byte[SealedPsk.NonceLength + SealedPsk.TagLength]));
        Assert.Null(SealedPsk.Open(oneTime, challenge, Conversation, uploader, NewIdentity().Pub, new byte[SealedPsk.MaxBoxLength + 1]));
        Assert.Null(SealedPsk.Open(oneTime, challenge[..10], Conversation, uploader, NewIdentity().Pub, new byte[40]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(33)]
    public void Seal_RefusesAPskOfTheWrongLength(int length)
    {
        var (_, challenge) = RelayIdentityProof.CreateChallenge();
        Assert.Throws<ArgumentException>(() => SealedPsk.Seal(challenge, Conversation, NewIdentity().Pub, new byte[length]));
    }
}

public class ChannelKeyProofTests
{
    private static readonly byte[] Key = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
    private static readonly byte[] Challenge = Enumerable.Range(0, 64).Select(i => (byte)(i * 3)).ToArray();
    private static readonly byte[] Identity = Enumerable.Range(0, 32).Select(i => (byte)(255 - i)).ToArray();

    [Fact]
    public void Verifies()
        => Assert.True(ChannelKeyProof.Verify(Key, Challenge, Identity, "Chat", ChannelKeyProof.Compute(Key, Challenge, Identity, "Chat")));

    [Fact]
    public void IsBoundToIdentityChallengeNameAndKey()
    {
        var proof = ChannelKeyProof.Compute(Key, Challenge, Identity, "Chat");
        var otherIdentity = (byte[])Identity.Clone();
        otherIdentity[0] ^= 1;
        Assert.False(ChannelKeyProof.Verify(Key, Challenge, otherIdentity, "Chat", proof));
        Assert.False(ChannelKeyProof.Verify(Key, Challenge.Reverse().ToArray(), Identity, "Chat", proof));
        Assert.False(ChannelKeyProof.Verify(Key, Challenge, Identity, "Chat2", proof));
        Assert.False(ChannelKeyProof.Verify(Key.Reverse().ToArray(), Challenge, Identity, "Chat", proof));
    }

    [Fact]
    public void AnEmptyKeyProvesNothing()
        => Assert.False(ChannelKeyProof.Verify([], Challenge, Identity, "Chat", ChannelKeyProof.Compute([], Challenge, Identity, "Chat")));
}

public class ServicesWireTests
{
    [Fact]
    public void Records_RoundTripAsCamelCaseJson_WithoutNulls()
    {
        var page = new HistoryPageResponse([new HistoryPacket("msh/US/2/e/LongFast/!0000000a", [1, 2, 3], 42)], More: true, AsOfMs: 7);
        var json = Encoding.UTF8.GetString(ServicesJson.Serialize(page));
        Assert.Contains("\"relayTimeMs\":42", json);
        Assert.Contains("\"payload\":\"AQID\"", json); // bytes as base64
        var back = ServicesJson.Deserialize<HistoryPageResponse>(Encoding.UTF8.GetBytes(json))!;
        Assert.Equal(page.Packets[0].Payload, back.Packets[0].Payload);
        Assert.True(back.More);

        var me = Encoding.UTF8.GetString(ServicesJson.Serialize(new AccessMeResponse(ServicesAccess.Anonymous)));
        Assert.Equal("{\"access\":\"anonymous\"}", me);

        var registration = new PushRegistration("https://fcm.googleapis.com/x", "p", "a", "c", [new PushChannelEntry("Chat", "cHJvb2Y=")], true, [5u]);
        var regBack = ServicesJson.Deserialize<PushRegistration>(ServicesJson.Serialize(registration))!;
        Assert.Equal(registration.Channels, regBack.Channels);
        Assert.Equal(new uint[] { 5 }, regBack.MutedDirects!);
    }

    [Fact]
    public void Deserialize_NeverThrows() => Assert.Null(ServicesJson.Deserialize<TokenRequest>("{nope"u8));

    [Fact]
    public void EveryRequestRecord_HasDataAnnotationsOnItsConstructorParameters()
    {
        // MVC validates positional records through their constructor parameters (attributes on properties are refused).
        foreach (var type in new[] { typeof(TokenRequest), typeof(AccessRequestBody), typeof(AdminKeyBody), typeof(HistorySyncRequest),
                     typeof(HistoryStatusRequest), typeof(HistoryPageRequest), typeof(LeaseBody), typeof(AdminConversationBody),
                     typeof(AdminClearLeaseBody), typeof(PushRegistration), typeof(PushUnregisterBody), typeof(PushCheckBody), typeof(PushLeaseBody) })
        {
            var parameters = type.GetConstructors().Single().GetParameters();
            Assert.Contains(parameters, p => p.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.ValidationAttribute), false).Length > 0);
            foreach (var property in type.GetProperties())
                Assert.Empty(property.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.ValidationAttribute), false));
        }
    }

    [Fact]
    public void Routes_AreUnderApiV1_ExceptHealth()
    {
        foreach (var field in typeof(ServicesRoutes).GetFields().Where(f => f.IsLiteral && f.Name is not ("Base" or "HealthLive" or "HealthReady")))
            Assert.StartsWith("/api/v1/", (string)field.GetValue(null)!);
        Assert.Equal("/api/v1/hub", ServicesHub.Path);
    }

    [Fact]
    public void WithConversation_EscapesTheId()
        => Assert.Equal("/api/v1/history/leases/ch%3A8%3A93930c0a29ca50c3%3Aa%2Fb",
            ServicesRoutes.WithConversation(ServicesRoutes.HistoryLease, "ch:8:93930c0a29ca50c3:a/b"));

    [Fact]
    public void RelayOwnedProperties()
    {
        Assert.True(RelayProperties.IsRelayOwned(RelayProperties.Source));
        Assert.True(RelayProperties.IsRelayOwned(RelayProperties.Key));
        Assert.True(RelayProperties.IsRelayOwned(RelayProperties.Time));
        Assert.True(RelayProperties.IsRelayOwned("relay-anything"));
        Assert.False(RelayProperties.IsRelayOwned(RelayProperties.ServerTime));
        Assert.False(RelayProperties.IsRelayOwned(null));
    }

    [Fact]
    public void HubGroups_AreByKeyAndConversation()
    {
        Assert.Equal("key:abc=", ServicesHub.KeyGroup("abc="));
        Assert.Equal("conv:dm:0000000a:0000000b", ServicesHub.ConversationGroup("dm:0000000a:0000000b"));
        Assert.NotEqual(ServicesHub.AdminsGroup, ServicesHub.KeyGroup("admins"));
    }
}

public class MeshEnvelopeHeaderTests
{
    // Hand-encoded protobuf: ServiceEnvelope { packet (1), channel_id (2) }, MeshPacket { from (1, fixed32), to (2, fixed32),
    // channel (3, varint), decoded (4) | encrypted (5), id (6, fixed32) }.
    private static byte[] Envelope(uint from, uint to, byte channel, bool encrypted, uint id, string channelId)
    {
        var packet = new List<byte>();
        packet.Add(0x0d); packet.AddRange(BitConverter.GetBytes(from));
        packet.Add(0x15); packet.AddRange(BitConverter.GetBytes(to));
        packet.Add(0x18); packet.Add(channel);
        packet.Add((byte)(encrypted ? 0x2a : 0x22)); packet.Add(2); packet.Add(0x08); packet.Add(0x01);
        packet.Add(0x35); packet.AddRange(BitConverter.GetBytes(id));
        var name = Encoding.UTF8.GetBytes(channelId);
        var envelope = new List<byte> { 0x0a, (byte)packet.Count };
        envelope.AddRange(packet);
        envelope.Add(0x12); envelope.Add((byte)name.Length); envelope.AddRange(name);
        return [.. envelope];
    }

    [Fact]
    public void ReadsEncryptedChannelPacket()
    {
        Assert.True(MeshEnvelope.TryReadHeader("msh/US/2/e/LongFast/!0000000a", Envelope(10, 0xFFFFFFFF, 8, true, 77, "LongFast"), out var h));
        Assert.Equal(ConversationId.Channel("LongFast", 8), h.Conversation);
        Assert.Equal((10u, 0xFFFFFFFFu, 77u), (h.From, h.To, h.Id));
        Assert.True(h.Encrypted);
    }

    [Fact]
    public void DecodedPacket_IsNotEncrypted()
    {
        Assert.True(MeshEnvelope.TryReadHeader("msh/US/2/e/LongFast/!0000000a", Envelope(10, 0xFFFFFFFF, 0, false, 77, "LongFast"), out var h));
        Assert.False(h.Encrypted);
    }

    [Fact]
    public void PkiPacket_IsADirectConversation_AndTryReadAgrees()
    {
        var payload = Envelope(10, 11, 0, true, 5, "PKI");
        Assert.True(MeshEnvelope.TryReadHeader("msh/US/2/e/PKI/!0000000a", payload, out var h));
        Assert.Equal(ConversationId.Direct(10, 11), h.Conversation);
        Assert.Equal(11u, h.To);
        Assert.True(MeshEnvelope.TryRead("msh/US/2/e/PKI/!0000000a", payload, out var c, out var from, out var id));
        Assert.Equal((h.Conversation, 10u, 5u), (c, from, id));
    }

    [Fact]
    public void Garbage_IsRefused() => Assert.False(MeshEnvelope.TryReadHeader("msh/US/2/e/x/!1", [0xff, 0xff], out _));
}
