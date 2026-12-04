using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using RelayMessenger.Shared;

namespace RelayMessenger.Shared.UnitTests;

public class RelayIdentityProofTests
{
    private static (byte[] Priv, byte[] Pub) NewIdentity()
    {
        // The same raw 32-byte X25519 keys Meshtastic PKI uses.
        var gen = new X25519KeyPairGenerator();
        gen.Init(new X25519KeyGenerationParameters(new SecureRandom()));
        var pair = gen.GenerateKeyPair();
        return (((X25519PrivateKeyParameters)pair.Private).GetEncoded(), ((X25519PublicKeyParameters)pair.Public).GetEncoded());
    }

    [Fact]
    public void RightKey_Verifies()
    {
        var (priv, pub) = NewIdentity();
        var (oneTime, challenge) = RelayIdentityProof.CreateChallenge();
        var answer = RelayIdentityProof.Answer(priv, challenge, "client-1");
        Assert.NotNull(answer);
        Assert.True(RelayIdentityProof.Verify(oneTime, pub, challenge, "client-1", answer));
    }

    [Fact]
    public void SomeoneElsesPublicKey_DoesNotVerify()
    {
        var (priv, _) = NewIdentity();
        var (_, victimPub) = NewIdentity();
        var (oneTime, challenge) = RelayIdentityProof.CreateChallenge();
        var answer = RelayIdentityProof.Answer(priv, challenge, "c")!;
        Assert.False(RelayIdentityProof.Verify(oneTime, victimPub, challenge, "c", answer));
    }

    [Fact]
    public void Answer_IsBoundToClientIdAndChallenge()
    {
        var (priv, pub) = NewIdentity();
        var (oneTime, challenge) = RelayIdentityProof.CreateChallenge();
        var answer = RelayIdentityProof.Answer(priv, challenge, "a")!;
        Assert.False(RelayIdentityProof.Verify(oneTime, pub, challenge, "b", answer));

        var (oneTime2, challenge2) = RelayIdentityProof.CreateChallenge();
        Assert.False(RelayIdentityProof.Verify(oneTime2, pub, challenge2, "a", answer)); // replayed answer
    }

    [Fact]
    public void LowOrderKey_IsRejected()
    {
        var (oneTime, challenge) = RelayIdentityProof.CreateChallenge();
        var zeroKey = new byte[32];
        Assert.False(RelayIdentityProof.Verify(oneTime, zeroKey, challenge, "c", new byte[32]));
        var badChallenge = new byte[RelayIdentityProof.ChallengeLength]; // one-time key all zeros
        Assert.Null(RelayIdentityProof.Answer(NewIdentity().Priv, badChallenge, "c"));
    }

    [Fact]
    public void Hello_IsThePublicKeyAlone()
    {
        var (_, pub) = NewIdentity();
        var hello = RelayIdentityProof.CreateHello(pub);
        Assert.True(RelayIdentityProof.TryParseHello(hello, out var key));
        Assert.Equal(pub, key);
        Assert.False(RelayIdentityProof.TryParseHello(hello.AsSpan(1), out _));
        Assert.False(RelayIdentityProof.TryParseHello([.. hello, 1, 2, 3, 4], out _)); // the old key ‖ node form
    }
}

public class MeshNodeNumberTests
{
    [Fact]
    public void Crc32_MatchesTheStandardCheckValue()
        => Assert.Equal(0xCBF43926u, MeshNodeNumber.Crc32("123456789"u8)); // CRC-32/ISO-HDLC check value, as zlib and the firmware

    [Fact]
    public void NodeNumber_IsTheCrc32OfThePublicKey()
    {
        var key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        Assert.Equal(MeshNodeNumber.Crc32(key), MeshNodeNumber.FromPublicKey(key));
        Assert.Equal(0x87E6EC25u, MeshNodeNumber.Crc32(key)); // python3 zlib.crc32(bytes(range(1, 33)))
    }

    [Theory]
    [InlineData(0u, false)]
    [InlineData(3u, false)]
    [InlineData(0xFFFFFFFFu, false)]
    [InlineData(4u, true)]
    [InlineData(0xa1b2c3d4u, true)]
    public void IsUsable_RejectsReservedNumbers(uint node, bool usable) => Assert.Equal(usable, MeshNodeNumber.IsUsable(node));
}

public class ConversationIdTests
{
    [Fact]
    public void Channel_RoundTrips()
    {
        var id = ConversationId.Channel("Long:Fast", 8);
        Assert.Equal("ch:8:Long:Fast", id.ToString());
        Assert.True(ConversationId.TryParse(id.ToString(), out var back));
        Assert.Equal(id, back);
    }

    [Fact]
    public void Direct_IsUnordered()
    {
        var a = ConversationId.Direct(0xa1b2c3d4, 0x11223344);
        var b = ConversationId.Direct(0x11223344, 0xa1b2c3d4);
        Assert.Equal(a, b);
        Assert.Equal("dm:11223344:a1b2c3d4", a.ToString());
        Assert.True(ConversationId.TryParse(a.ToString(), out var back));
        Assert.Equal(a, back);
        Assert.True(a.Includes(0x11223344));
        Assert.False(a.Includes(0x55555555));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ch:256:x")]
    [InlineData("ch:8:")]
    [InlineData("ch:-1:x")]
    [InlineData("dm:a1b2c3d4:11223344")] // not normalized
    [InlineData("dm:11223344:11223344")]
    [InlineData("dm:00000000:11223344")]
    [InlineData("dm:11223344:ffffffff")]
    [InlineData("dm:1122:a1b2c3d4")]
    [InlineData("xx:1:y")]
    public void Malformed_IsRejected(string? text) => Assert.False(ConversationId.TryParse(text, out _));
}

public class RelayJsonTests
{
    [Fact]
    public void Request_RoundTrips_AndLeavesOutNulls()
    {
        var req = new RelayRequest { Op = RelayOps.Fetch, Id = "7", Conversation = "ch:8:LongFast", Limit = 100 };
        var bytes = RelayJson.Serialize(req);
        var json = System.Text.Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("sinceMs", json);
        Assert.Contains("\"op\":\"history.fetch\"", json);
        Assert.Equal(req, RelayJson.Deserialize<RelayRequest>(bytes));
    }

    [Fact]
    public void Response_WithNestedTypes_RoundTrips()
    {
        var resp = new RelayResponse
        {
            Op = RelayOps.AdminList, Id = "9",
            Statuses = [new ConversationStatus("ch:8:LongFast", true, true, 3, 1700000000000)],
            Admin = new AdminOverview(50000, 12, [new KeptChannelInfo("ch:8:LongFast", "!0a0b0c0d", 1)], [new ConversationUsage("ch:8:LongFast", 12, 2, 1, 2)]),
        };
        var back = RelayJson.Deserialize<RelayResponse>(RelayJson.Serialize(resp))!;
        Assert.Equal(resp.Statuses[0], back.Statuses![0]);
        Assert.Equal(resp.Admin.Kept[0], back.Admin!.Kept[0]);
        Assert.Equal(resp.Admin.Usage[0], back.Admin.Usage[0]);
        var req = new RelayRequest { Op = RelayOps.Summary, Conversations = ["ch:8:LongFast"], SeenMs = new() { ["ch:8:LongFast"] = 5 } };
        Assert.Equal(5, RelayJson.Deserialize<RelayRequest>(RelayJson.Serialize(req))!.SeenMs!["ch:8:LongFast"]);
    }

    [Fact]
    public void Phase2Fields_RoundTrip()
    {
        var resp = new RelayResponse
        {
            Op = RelayOps.AdminList,
            Status = new ConversationStatus("ch:8:LongFast", true, false, 0, null, Mine: true, Request: RelayRequestStates.Pending),
            Leases = ["dm:11223344:a1b2c3d4"],
            Admin = new AdminOverview(1, 0, [], [],
                [new AccessRequestInfo("k", "!a1b2c3d4", "Alice", "ch:61:Hiking", 5)],
                [new ApprovedInfo("k2", "!11223344", "Bob", "!0a0b0c0d", 6, 2)],
                [new LeaseInfo("ch:61:Hiking", "!11223344", "k2", 7)]),
        };
        var back = RelayJson.Deserialize<RelayResponse>(RelayJson.Serialize(resp))!;
        Assert.Equal(resp.Status, back.Status);
        Assert.Equal(resp.Leases, back.Leases);
        Assert.Equal(resp.Admin.Requests![0], back.Admin!.Requests![0]);
        Assert.Equal(resp.Admin.Approved![0], back.Admin.Approved![0]);
        Assert.Equal(resp.Admin.Leases![0], back.Admin.Leases![0]);
        var oldShape = RelayJson.Deserialize<RelayResponse>("""{"op":"history.status","status":{"conversation":"ch:8:LongFast","stored":true,"kept":true,"newer":0}}"""u8)!;
        Assert.False(oldShape.Status!.Mine);
        Assert.Null(oldShape.Status.Request);
    }

    [Fact]
    public void Options_UseCompileTimeMetadata()
        => Assert.NotNull(RelayJson.Options.TypeInfoResolver); // works where reflection serialization is off (trimmed builds)

    [Fact]
    public void Garbage_GivesNull()
    {
        Assert.Null(RelayJson.Deserialize<RelayRequest>("not json"u8));
        Assert.Null(RelayJson.Deserialize<RelayRequest>("{\"id\":\"1\"}"u8)); // op is required
    }
}
