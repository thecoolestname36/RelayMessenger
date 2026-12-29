using System.Text.Json.Serialization;
using Org.BouncyCastle.Math.EC.Rfc7748;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Shared.UnitTests;

/// <summary>Test identities: X25519 key pairs from fixed private keys.</summary>
internal static class TestKeys
{
    public static byte[] PublicOf(string privateHex)
    {
        var publicKey = new byte[32];
        X25519.ScalarMultBase(Convert.FromHexString(privateHex), 0, publicKey, 0);
        return publicKey;
    }

    public static readonly byte[] Alice = PublicOf("1111111111111111111111111111111111111111111111111111111111111111");
    public static readonly byte[] Bob = PublicOf("2222222222222222222222222222222222222222222222222222222222222222");

    /// <summary>Two real keys with one node number (the relay tests' pinned pair).</summary>
    public static readonly byte[] SameNodeOne = PublicOf("780a41c347baaec0561cd66f317f20e2a7c66d5b5bf19dc8b853048594e91575");
    public static readonly byte[] SameNodeTwo = PublicOf("98879972d26e005c16d28548f9452bd25bdb57f60e3a3969c4c78969620c6570");
}

/// <summary>Conversation ids by public keys (docs/no-server-keys-plan.md §2.1).</summary>
public class ConversationIdsByKeyTests
{
    private static readonly string KeyId16 = ChannelSigner.Derive(Convert.FromHexString(ChannelSignatureTests.Psk16))!.KeyId;

    [Fact]
    public void AChannelAndADm_RoundTrip()
    {
        var channel = ChannelSigner.ConversationId("a:b", Convert.FromHexString(ChannelSignatureTests.Psk16));
        Assert.True(KeyedConversationId.TryParse(channel.ToString(), out var back));
        Assert.Equal(channel, back);
        Assert.Equal("a:b", back.ChannelName);
        Assert.Equal(KeyId16, back.KeyId);

        var dm = KeyedConversationId.Direct(TestKeys.Alice, TestKeys.Bob);
        Assert.True(KeyedConversationId.TryParse(dm.ToString(), out var dmBack));
        Assert.Equal(dm, dmBack);
        Assert.True(dmBack.IsMessage);
        Assert.False(back.IsMessage);
        Assert.Null(back.ChannelId);
        Assert.Null(dmBack.ChannelId);
        Assert.Null(dmBack.KeyId);
        Assert.False(dmBack.IsKeyless);
        Assert.False(dmBack.TryGetChannelKey(out _));
    }

    [Fact]
    public void AChannelsDirectSide_RoundTrips_AndTellsNoName()
    {
        var channelId = DirectChannelKeys.Derive("Hikers", Convert.FromHexString(ChannelSignatureTests.Psk16)).ChannelId;
        var side = KeyedConversationId.DirectChannel(channelId);
        Assert.Equal($"dc:{channelId}", side.ToString());
        Assert.True(KeyedConversationId.TryParse(side.ToString(), out var back));
        Assert.Equal(side, back);
        Assert.Equal(channelId, back.ChannelId);
        Assert.False(back.IsMessage); // a Direct channel is no message
        Assert.Null(back.ChannelName);
        Assert.Null(back.KeyId);
        Assert.False(back.IsKeyless);
        Assert.True(back.TryGetChannelKey(out var key));
        Assert.Equal(channelId, Convert.ToHexStringLower(key));
        Assert.False(back.IncludesKey(key));

        Assert.True(ConversationId.TryParse(back.Bucket.ToString(), out var bucket)); // filed under the exact channel
        Assert.Equal(back.Bucket, bucket);
        Assert.Equal(channelId, bucket.ChannelId);
        Assert.False(bucket.IsMessage);
        Assert.False(bucket.HasKeys);
        Assert.Null(bucket.NodeBucket);
        Assert.Throws<ArgumentException>(() => KeyedConversationId.DirectChannel("Hikers"));
    }

    [Fact]
    public void ADmOfTwoKeys_IsTheSame_InEitherOrder()
    {
        var ab = KeyedConversationId.Direct(TestKeys.Alice, TestKeys.Bob);
        var ba = KeyedConversationId.Direct(TestKeys.Bob, TestKeys.Alice);
        Assert.Equal(ab, ba);
        Assert.Equal(ab.ToString(), ba.ToString());
        var (lo, hi) = string.CompareOrdinal(Convert.ToHexStringLower(TestKeys.Alice), Convert.ToHexStringLower(TestKeys.Bob)) < 0
            ? (TestKeys.Alice, TestKeys.Bob) : (TestKeys.Bob, TestKeys.Alice);
        Assert.Equal($"dm:{Convert.ToHexStringLower(lo)}:{Convert.ToHexStringLower(hi)}", ab.ToString());
        Assert.True(ab.IncludesKey(TestKeys.Alice));
        Assert.True(ab.IncludesKey(TestKeys.Bob));
        Assert.Equal(TestKeys.Bob, ab.PeerOf(TestKeys.Alice));
        Assert.Equal(TestKeys.Alice, ab.PeerOf(TestKeys.Bob));
        Assert.Null(ab.PeerOf(TestKeys.SameNodeOne));
    }

    [Fact]
    public void ADmsBucket_IsItsKeyPair_AndItsNodeBucketThePairOfItsNodes()
    {
        var dm = KeyedConversationId.Direct(TestKeys.Alice, TestKeys.Bob);
        Assert.True(dm.Bucket.HasKeys);
        Assert.Equal(dm.ToString(), dm.Bucket.ToString());
        Assert.True(ConversationId.TryParse(dm.Bucket.ToString(), out var bucket));
        Assert.Equal(dm.Bucket, bucket);
        Assert.Equal(ConversationId.Direct(MeshNodeNumber.FromPublicKey(TestKeys.Alice), MeshNodeNumber.FromPublicKey(TestKeys.Bob)), dm.Bucket.NodeBucket);
        Assert.Equal(0u, dm.Bucket.NodeA);
    }

    [Fact]
    public void TwoKeysWithOneNodeNumber_NameNoDm()
    {
        Assert.Equal(MeshNodeNumber.FromPublicKey(TestKeys.SameNodeOne), MeshNodeNumber.FromPublicKey(TestKeys.SameNodeTwo));
        Assert.Throws<ArgumentException>(() => KeyedConversationId.Direct(TestKeys.SameNodeOne, TestKeys.SameNodeTwo));
        Assert.Throws<ArgumentException>(() => KeyedConversationId.Direct(TestKeys.Alice, TestKeys.Alice));
        Assert.Throws<ArgumentException>(() => KeyedConversationId.Direct(TestKeys.Alice, TestKeys.Bob.AsSpan(1)));
        var (one, two) = (Convert.ToHexStringLower(TestKeys.SameNodeOne), Convert.ToHexStringLower(TestKeys.SameNodeTwo));
        var text = string.CompareOrdinal(one, two) < 0 ? $"dm:{one}:{two}" : $"dm:{two}:{one}";
        Assert.False(KeyedConversationId.TryParse(text, out _));
        Assert.False(ConversationId.TryParse(text, out _));
    }

    [Fact]
    public void ADmByNodeNumbers_DoesNotParse()
    {
        Assert.False(KeyedConversationId.TryParse("dm:0000000a:0000000b", out _));
        Assert.True(ConversationId.TryParse("dm:0000000a:0000000b", out var bucket)); // still a storage bucket, for a packet with no key
        Assert.False(bucket.HasKeys);
    }

    [Fact]
    public void AnOldSixteenHexKeyId_DoesNotParse()
    {
        Assert.False(KeyedConversationId.TryParse("ch:8:93930c0a29ca50c3:LongFast", out _));
        Assert.False(KeyedConversationId.TryParse("ch:8:LongFast", out _));
    }

    [Theory]
    [InlineData("ch:08:{k}:LongFast")]
    [InlineData("ch:256:{k}:LongFast")]
    [InlineData("ch:8:{K}:LongFast")]
    [InlineData("ch:8:{k}:")]
    [InlineData("ch:8:{k}:bad\nname")]
    [InlineData("xx:8:{k}:LongFast")]
    [InlineData("dm:{hi}:{lo}")]
    [InlineData("dm:{K}:{hi}")]
    [InlineData("dc:{K}")]
    [InlineData("dc:{k}0")]
    [InlineData("dc:{k}:Hikers")]
    [InlineData("dc:")]
    [InlineData("dc")]
    [InlineData("")]
    [InlineData(null)]
    public void Rejects(string? template)
    {
        var dm = KeyedConversationId.Direct(TestKeys.Alice, TestKeys.Bob);
        var text = template?.Replace("{k}", KeyId16).Replace("{K}", KeyId16.ToUpperInvariant())
            .Replace("{lo}", dm.KeyLo).Replace("{hi}", dm.KeyHi);
        Assert.False(KeyedConversationId.TryParse(text, out _));
    }

    [Fact]
    public void TheLongestConversationId_FitsMaxLength()
    {
        var channel = KeyedConversationId.Channel(new string('n', ConversationId.MaxChannelNameLength), 255, KeyId16);
        Assert.Equal(104, channel.ToString().Length);
        Assert.Equal(67, KeyedConversationId.DirectChannel(KeyId16).ToString().Length);
        var dm = KeyedConversationId.Direct(TestKeys.Alice, TestKeys.Bob);
        Assert.Equal(132, dm.ToString().Length);
        Assert.Equal(132, KeyedConversationId.MaxLength);
        Assert.True(KeyedConversationId.TryParse(dm.ToString(), out _));
        Assert.False(KeyedConversationId.TryParse(dm.ToString() + "0", out _));
    }

    [Fact]
    public void ABucket_IsSharedByEveryKeyOfOneNameAndHash()
    {
        var a = KeyedConversationId.Channel("Chat", 3, new string('1', 64));
        var b = KeyedConversationId.Channel("Chat", 3, new string('2', 64));
        Assert.NotEqual(a, b);
        Assert.Equal(a.Bucket, b.Bucket);
        Assert.Equal("ch:3:Chat", a.Bucket.ToString());
        Assert.Throws<ArgumentException>(() => KeyedConversationId.Channel("x", 1, "93930c0a29ca50c3"));
    }
}

/// <summary>The one membership rule (docs/no-server-keys-plan.md §2.2).</summary>
public class MembershipRuleTests
{
    private static readonly byte[] Psk = Convert.FromHexString(ChannelSignatureTests.Psk16);
    private static readonly ChannelSigningKey Key = ChannelSigner.Derive(Psk)!;
    private static readonly KeyedConversationId Channel = ChannelSigner.ConversationId("Test", Psk);
    private static string Certificate(byte[] member, string name = "Test")
        => Convert.ToBase64String(ChannelSigner.SignMember(Key, member, name));

    [Fact]
    public void AMember_WithItsCertificate()
        => Assert.True(MembershipRule.IsMember(TestKeys.Alice, Channel, Certificate(TestKeys.Alice)));

    [Fact]
    public void AnotherIdentity_WithThatSameCertificate_IsNot()
        => Assert.False(MembershipRule.IsMember(TestKeys.Bob, Channel, Certificate(TestKeys.Alice)));

    [Fact]
    public void ACertificateForAnotherChannelName_IsNot()
    {
        Assert.False(MembershipRule.IsMember(TestKeys.Alice, Channel, Certificate(TestKeys.Alice, "Other")));
        var other = ChannelSigner.ConversationId("Test", Convert.FromHexString(ChannelSignatureTests.Psk32));
        Assert.False(MembershipRule.IsMember(TestKeys.Alice, other, Certificate(TestKeys.Alice))); // another channel key
    }

    [Fact]
    public void NoCertificate_OrABadOne_IsNot()
    {
        Assert.False(MembershipRule.IsMember(TestKeys.Alice, Channel, null));
        Assert.False(MembershipRule.IsMember(TestKeys.Alice, Channel, "nope"));
        Assert.False(MembershipRule.IsMember(TestKeys.Alice, Channel, Convert.ToBase64String(new byte[64])));
        Assert.False(MembershipRule.IsMember(TestKeys.Alice.AsSpan(1), Channel, Certificate(TestKeys.Alice)));
        Assert.False(MembershipRule.IsMember(TestKeys.Alice, null, Certificate(TestKeys.Alice)));
    }

    [Fact]
    public void ADirectSide_TakesItsOwnCertificateOnly()
    {
        var direct = DirectChannelKeys.Derive("Test", Psk);
        var side = KeyedConversationId.DirectChannel(direct.ChannelId);
        var certificate = Convert.ToBase64String(DirectChannelKeys.SignMember(direct, TestKeys.Alice));
        Assert.True(MembershipRule.IsMember(TestKeys.Alice, side, certificate));
        Assert.False(MembershipRule.IsMember(TestKeys.Bob, side, certificate)); // copied
        Assert.False(MembershipRule.IsMember(TestKeys.Alice, side, Certificate(TestKeys.Alice))); // of the Broadcast side
        Assert.False(MembershipRule.IsMember(TestKeys.Alice, Channel, certificate)); // and the other way round
        Assert.False(MembershipRule.IsMember(TestKeys.Alice, KeyedConversationId.DirectChannel(DirectChannelKeys.Derive("Other", Psk).ChannelId), certificate));
        Assert.False(MembershipRule.IsMember(TestKeys.Alice, side, null));
        Assert.False(MembershipRule.IsMember(TestKeys.Alice, KeyedConversationId.DirectChannel(ChannelKeyId.Keyless), certificate)); // 64 zeros are no key here either
    }

    [Fact]
    public void AChannelWithNoKey_ItsBroadcastSideTakesAnyProvenKey_ItsDirectSideACertificate()
    {
        var broadcast = ChannelSigner.ConversationId("Open", []);
        Assert.True(MembershipRule.IsMember(TestKeys.Alice, broadcast, null));
        Assert.True(MembershipRule.IsMember(TestKeys.Bob, broadcast, null));
        Assert.False(MembershipRule.IsMember([], broadcast, null)); // but no caller without one

        var direct = DirectChannelKeys.Derive("Open", []);
        var side = KeyedConversationId.DirectChannel(direct.ChannelId);
        Assert.False(MembershipRule.IsMember(TestKeys.Alice, side, null));
        Assert.True(MembershipRule.IsMember(TestKeys.Alice, side, Convert.ToBase64String(DirectChannelKeys.SignMember(direct, TestKeys.Alice))));
    }

    [Fact]
    public void NamingAChannelThatHasAKey_AsOneThatHasNone_OpensNothing()
    {
        // The two share the bucket (name, hash): the claim "there is no key" with that channel's hash must not pass.
        var keyed = ChannelSigner.ConversationId("Test", Convert.FromHexString(ChannelSignatureTests.Psk32));
        var claimed = KeyedConversationId.Channel("Test", keyed.ChannelHash, ChannelKeyId.Keyless);
        Assert.Equal(keyed.Bucket, claimed.Bucket);
        Assert.False(MembershipRule.IsMember(TestKeys.Alice, claimed, null));
        Assert.False(MembershipRule.IsMember(TestKeys.Alice, claimed, Certificate(TestKeys.Alice)));

        // One key in 256 has bytes that XOR to 0 and leaves the name's own hash: the bucket cannot tell the two apart, the ids do.
        // So whatever is approved or served has to be looked up by the whole id, never by its bucket.
        Assert.Equal(ChannelSigner.ConversationId("Test", []).Bucket, Channel.Bucket);
        Assert.NotEqual(ChannelSigner.ConversationId("Test", []), Channel);
    }

    [Fact]
    public void AKeyIdThatIsNoKey_HasNoMember()
    {
        var notAKey = KeyedConversationId.Channel("Test", Channel.ChannelHash, Convert.ToHexStringLower(new byte[] { 1 }.Concat(new byte[31]).ToArray()));
        Assert.False(MembershipRule.IsMember(TestKeys.Alice, notAKey, Certificate(TestKeys.Alice)));
    }

    [Fact]
    public void EachPartyOfADm_IsAMember_WithoutACertificate()
    {
        var dm = KeyedConversationId.Direct(TestKeys.Alice, TestKeys.SameNodeOne);
        Assert.True(MembershipRule.IsMember(TestKeys.Alice, dm, null));
        Assert.True(MembershipRule.IsMember(TestKeys.SameNodeOne, dm, null));
        Assert.False(MembershipRule.IsMember(TestKeys.Bob, dm, null));
    }

    [Fact]
    public void AThirdKeyWithAPartysNodeNumber_IsNot()
    {
        var dm = KeyedConversationId.Direct(TestKeys.Alice, TestKeys.SameNodeOne);
        Assert.False(MembershipRule.IsMember(TestKeys.SameNodeTwo, dm, null));
    }
}

/// <summary>The contract carries no secret (docs/no-server-keys-plan.md §2.11, "Nothing private leaves the app").</summary>
public class NoKeyContractTests
{
    private static readonly string[] Forbidden = ["psk", "seal", "private", "secret"];

    [Fact]
    public void NoContract_CarriesAKey()
    {
        // Every record of the REST contract (each type the JSON context knows), with every record it holds.
        var roots = typeof(ServicesJsonContext).GetCustomAttributesData()
            .Where(a => a.AttributeType == typeof(JsonSerializableAttribute))
            .Select(a => (Type)a.ConstructorArguments[0].Value!).ToList();
        Assert.Contains(typeof(PushRegistration), roots);

        var seen = new HashSet<Type>();
        var queue = new Queue<Type>(roots);
        while (queue.TryDequeue(out var type))
        {
            type = type.IsArray ? type.GetElementType()! : type;
            if (type.Namespace != typeof(ServicesJson).Namespace || !seen.Add(type)) continue;
            Assert.DoesNotContain(Forbidden, f => type.Name.Contains(f, StringComparison.OrdinalIgnoreCase));
            foreach (var property in type.GetProperties())
            {
                Assert.DoesNotContain(Forbidden, f => property.Name.Contains(f, StringComparison.OrdinalIgnoreCase));
                queue.Enqueue(property.PropertyType);
            }
        }
        Assert.Contains(typeof(ConversationProof), seen);

        // The relay's question has two names and three numbers in the clear; its only key is a public one, the proven sender's.
        Assert.Equal(["Channel", "From", "Hash", "Id", "To"], typeof(BroadcastQuestion).GetProperties().Select(p => p.Name).Order());
        Assert.Equal(["Allowed", "Id"], typeof(BroadcastAnswer).GetProperties().Select(p => p.Name).Order());
        foreach (var added in new[] { typeof(ApprovalRequestBody), typeof(ApprovalStatusRequest), typeof(ApprovalStatusResponse), typeof(ApprovalBody),
                     typeof(ApprovalsOverview), typeof(PendingApproval), typeof(ApprovalDecision), typeof(ApprovalNews), typeof(WebLocation), typeof(WebPin), typeof(WebShare), typeof(HistoryLinkRequest), typeof(HistoryLinkResponse), typeof(ShownStamp) })
            Assert.Contains(added, seen);

        // No route names one, and no type of the contract's namespace is a sealed-key or key-proof type.
        foreach (var field in typeof(ServicesRoutes).GetFields().Where(f => f.IsLiteral))
            Assert.DoesNotContain(Forbidden, f => ((string)field.GetValue(null)!).Contains(f, StringComparison.OrdinalIgnoreCase));
        var contractTypes = typeof(ServicesJson).Assembly.GetTypes().Where(t => t.Namespace == typeof(ServicesJson).Namespace).Select(t => t.Name).ToList();
        Assert.DoesNotContain("SealedPsk", contractTypes);
        Assert.DoesNotContain("ChannelKeyProof", contractTypes);
        Assert.DoesNotContain("PushLeaseBody", contractTypes);
    }
}
