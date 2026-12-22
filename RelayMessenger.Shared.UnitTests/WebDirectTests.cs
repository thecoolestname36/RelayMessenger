using System.Text;
using Org.BouncyCastle.Math.EC.Rfc7748;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Shared.UnitTests;

/// <summary>The Direct message contract (docs/direct-delivery-plan.md): the topic, the sealed payload and its content.</summary>
public class WebTopicTests
{
    internal static byte[] Private(byte seed) => Enumerable.Range(0, 32).Select(i => (byte)(seed + i)).ToArray();

    internal static byte[] Public(byte[] priv)
    {
        var pub = new byte[32];
        X25519.ScalarMultBase(priv, 0, pub, 0);
        return pub;
    }

    private static readonly string KeyA = Convert.ToHexStringLower(Public(Private(1)));
    private static readonly string KeyB = Convert.ToHexStringLower(Public(Private(101)));

    [Fact]
    public void Build_MakesTheTopicAndItsParts()
    {
        var topic = WebTopic.Build(WebTopic.Text, Convert.FromHexString(KeyB), Convert.FromHexString(KeyA));
        Assert.Equal($"web/1/text/{KeyB}/{KeyA}", topic.Topic);
        Assert.Equal(KeyB, topic.To);
        Assert.Equal(Convert.FromHexString(KeyA), topic.FromKey);
        Assert.Equal(MeshNodeNumber.FromPublicKey(Convert.FromHexString(KeyB)), topic.ToNode);
        Assert.Equal(MeshNodeNumber.FromPublicKey(Convert.FromHexString(KeyA)), topic.FromNode);
    }

    [Fact]
    public void Build_RefusesWhatTheRelayWouldRefuse()
    {
        var a = Convert.FromHexString(KeyA);
        var b = Convert.FromHexString(KeyB);
        Assert.Throws<ArgumentException>(() => WebTopic.Build("ping", a, b));
        Assert.Throws<ArgumentException>(() => WebTopic.Build(WebTopic.Text, a[..31], b));
        Assert.Throws<ArgumentException>(() => WebTopic.Build(WebTopic.Text, a, new byte[33]));
        Assert.Throws<ArgumentException>(() => WebTopic.Build(WebTopic.Mode, a, a));
    }

    [Fact]
    public void Filters_NameTheKeyInTheRightPlace()
    {
        var a = Convert.FromHexString(KeyA);
        Assert.Equal($"web/1/+/{KeyA}/+", WebTopic.ToMeFilter(a));
        Assert.Equal($"web/1/+/+/{KeyA}", WebTopic.FromMeFilter(a));
        Assert.Equal("web/1/text/#", WebTopic.ServiceTextFilter);
        Assert.Equal("web/1/mode/#", WebTopic.ServiceModeFilter);
        Assert.Equal("web/1/ack/#", WebTopic.ServiceAckFilter);
        Assert.Equal("web/1/react/#", WebTopic.ServiceReactFilter);
    }

    [Theory]
    [InlineData("text", true)]
    [InlineData("mode", true)]
    [InlineData("ack", true)]
    [InlineData("react", true)]
    [InlineData("Text", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsKnownKind_IsTheFourKinds(string? kind, bool expected) => Assert.Equal(expected, WebTopic.IsKnownKind(kind));

    public static TheoryData<string?, bool> Topics()
    {
        var data = new TheoryData<string?, bool>
        {
            { $"web/1/text/{KeyB}/{KeyA}", true },
            { $"web/1/mode/{KeyB}/{KeyA}", true },
            { $"web/1/ack/{KeyB}/{KeyA}", true },
            { $"web/1/text/{KeyB.ToUpperInvariant()}/{KeyA}", false },
            { $"web/1/text/{KeyB[..63]}/{KeyA}", false },
            { $"web/1/text/{KeyB}0/{KeyA}", false },
            { $"web/1/text/{KeyB}/{KeyA[..63]}", false },
            { $"web/1/text/{KeyB[..63]}g/{KeyA}", false },
            { $"web/1/photo/{KeyB}/{KeyA}", false },
            { $"web/1/text/{KeyA}/{KeyA}", false },
            { $"web/1/text/{KeyB}/{KeyA}/", false },
            { $"web/1/text/{KeyB}/{KeyA}/x", false },
            { $"/web/1/text/{KeyB}/{KeyA}", false },
            { $"web/1/text/+/{KeyA}", false },
            { $"web/1/text/{KeyB}/+", false },
            { $"web/1/+/{KeyB}/{KeyA}", false },
            { "web/1/text/#", false },
            { $"web/2/text/{KeyB}/{KeyA}", false },
            { $"web/1/text/{KeyB}", false },
            { $"msh/1/text/{KeyB}/{KeyA}", false },
            { "", false },
            { null, false },
        };
        return data;
    }

    [Theory]
    [MemberData(nameof(Topics))]
    public void TryParse_AcceptsTheExactFormOnly(string? topic, bool good)
    {
        Assert.Equal(good, WebTopic.TryParse(topic, out var parsed));
        if (good) Assert.Equal(topic, parsed.Topic);
    }
}

public class WebMessageTests
{
    private static readonly byte[] PrivA = WebTopicTests.Private(1);
    private static readonly byte[] PrivB = WebTopicTests.Private(101);
    private static readonly byte[] PubA = WebTopicTests.Public(PrivA);
    private static readonly byte[] PubB = WebTopicTests.Public(PrivB);
    private static readonly byte[] Content = "{\"text\":\"hi\"}"u8.ToArray();

    // A sends to B.
    private static WebTopic AToB(string kind = WebTopic.Text) => WebTopic.Build(kind, PubB, PubA);

    [Fact]
    public void Seal_IsOpenedByTheRecipient()
    {
        var payload = WebMessage.Seal(PrivA, AToB(), 7, Content);
        Assert.Equal(Content, WebMessage.Open(PrivB, AToB(), payload));
    }

    [Fact]
    public void Seal_IsOpenedByTheSenderOnAnotherDevice()
    {
        var payload = WebMessage.Seal(PrivA, AToB(), 7, Content);
        Assert.Equal(Content, WebMessage.Open(PrivA, AToB(), payload));
    }

    [Fact]
    public void Seal_ByTheRecipientOpensForTheSender()
    {
        var payload = WebMessage.Seal(PrivB, AToB(), 7, Content);
        Assert.Equal(Content, WebMessage.Open(PrivA, AToB(), payload));
    }

    [Fact]
    public void Seal_UsesANewNonceEachTime()
        => Assert.NotEqual(WebMessage.Seal(PrivA, AToB(), 7, Content), WebMessage.Seal(PrivA, AToB(), 7, Content));

    [Fact]
    public void Open_RefusesAChangedTopic()
    {
        var payload = WebMessage.Seal(PrivA, AToB(), 7, Content);
        Assert.Null(WebMessage.Open(PrivB, AToB(WebTopic.Mode), payload));
        Assert.Null(WebMessage.Open(PrivB, WebTopic.Build(WebTopic.Text, PubA, PubB), payload));
        var other = WebTopicTests.Public(WebTopicTests.Private(200));
        Assert.Null(WebMessage.Open(PrivB, WebTopic.Build(WebTopic.Text, PubB, other), payload));
    }

    [Fact]
    public void Open_RefusesAKeyOfNeitherParty()
    {
        var payload = WebMessage.Seal(PrivA, AToB(), 7, Content);
        Assert.Null(WebMessage.Open(WebTopicTests.Private(200), AToB(), payload));
    }

    [Fact]
    public void Open_RefusesAChangedIdVersionOrByte()
    {
        var payload = WebMessage.Seal(PrivA, AToB(), 7, Content);
        for (var i = 0; i < payload.Length; i++)
        {
            var changed = (byte[])payload.Clone();
            changed[i] ^= 1;
            Assert.Null(WebMessage.Open(PrivB, AToB(), changed));
        }
        Assert.Null(WebMessage.Open(PrivB, AToB(), payload[..^1]));
        Assert.Null(WebMessage.Open(PrivB, AToB(), [.. payload, 0]));
    }

    [Fact]
    public void Open_NeverThrowsForBadInput()
    {
        Assert.Null(WebMessage.Open(PrivB, AToB(), []));
        Assert.Null(WebMessage.Open(PrivB, AToB(), new byte[100]));
        Assert.Null(WebMessage.Open(new byte[5], AToB(), new byte[100]));
        Assert.Null(WebMessage.Open(PrivB, null!, new byte[100]));
    }

    [Fact]
    public void Seal_RefusesAKeyOfNeitherParty()
        => Assert.Throws<ArgumentException>(() => WebMessage.Seal(WebTopicTests.Private(200), AToB(), 7, Content));

    [Fact]
    public void Seal_RefusesALowOrderKey()
    {
        // The all-zero key is of low order: agreeing with it gives an all-zero secret.
        var lowOrder = WebTopic.Build(WebTopic.Text, new byte[32], PubA);
        Assert.Throws<ArgumentException>(() => WebMessage.Seal(PrivA, lowOrder, 7, Content));
        var payload = WebMessage.Seal(PrivA, AToB(), 7, Content);
        Assert.Null(WebMessage.Open(PrivA, lowOrder, payload));
    }

    [Fact]
    public void Seal_RefusesAResultOverTheLimit()
    {
        var most = WebMessage.MaxPayloadLength - 1 - 4 - WebMessage.NonceLength - WebMessage.TagLength;
        Assert.Equal(WebMessage.MaxPayloadLength, WebMessage.Seal(PrivA, AToB(), 7, new byte[most]).Length);
        Assert.Throws<ArgumentException>(() => WebMessage.Seal(PrivA, AToB(), 7, new byte[most + 1]));
    }

    // Computed apart from this code, with Python's cryptography library: X25519, HKDF-SHA256 (no salt, the label), AESCCM.
    [Fact]
    public void Seal_MatchesThePinnedVector()
    {
        var nonce = Enumerable.Range(0xa0, 13).Select(i => (byte)i).ToArray();
        var content = "{\"text\":\"hi\",\"sentMs\":1700000000000,\"name\":\"Ann\"}"u8.ToArray();
        Assert.Equal("07a37cbc142093c8b755dc1b10e86cb426374ad16aa853ed0bdfc0b2b86d1c7c", Convert.ToHexStringLower(PubA));
        Assert.Equal("5714769d116bf76436ae74bc793d2c30ad1903c59ac5273805c7e2698b410c36", Convert.ToHexStringLower(PubB));

        var payload = WebMessage.Seal(PrivA, AToB(), 0x01020304, content, nonce);

        Assert.Equal("0104030201a0a1a2a3a4a5a6a7a8a9aaabaca7d24dd1ee2b4d201a4eade184d7c96c47b16f315b2ffb8b122520be9565740b00ff4b2c2b17cfb80c9ed3091432a6d171d864e232e6211792b3624ff5a7829149",
            Convert.ToHexStringLower(payload));
        Assert.Equal(content, WebMessage.Open(PrivB, AToB(), payload));
    }

    [Fact]
    public void TryReadId_ReadsTheIdWithoutAKey()
    {
        var payload = WebMessage.Seal(PrivA, AToB(), 0xDEADBEEF, Content);
        Assert.True(WebMessage.TryReadId(payload, out var id));
        Assert.Equal(0xDEADBEEFu, id);
    }

    [Fact]
    public void TryReadId_RefusesAWrongVersionAndWrongLengths()
    {
        var payload = WebMessage.Seal(PrivA, AToB(), 7, Content);
        var wrongVersion = (byte[])payload.Clone();
        wrongVersion[0] = 2;
        Assert.False(WebMessage.TryReadId(wrongVersion, out _));
        Assert.False(WebMessage.TryReadId([], out _));
        Assert.False(WebMessage.TryReadId(payload[..(1 + 4 + 13 + 16 - 1)], out _));
        Assert.False(WebMessage.TryReadId(new byte[WebMessage.MaxPayloadLength + 1], out _));
        var tooLong = new byte[WebMessage.MaxPayloadLength + 1];
        tooLong[0] = WebMessage.Version;
        Assert.False(WebMessage.TryReadId(tooLong, out _));
        var shortest = new byte[1 + 4 + 13 + 16];
        shortest[0] = WebMessage.Version;
        Assert.True(WebMessage.TryReadId(shortest, out _));
    }

    [Fact]
    public void Text_FitsInOnePayloadHoweverJsonEscapesIt()
    {
        // U+0000 is escaped as \u0000: six bytes for each byte of text.
        var text = new string('\0', WebMessage.MaxTextBytes);
        var json = ServicesJson.Serialize(new WebText(text, 1, "n", "i"));
        Assert.True(json.Length > 6 * WebMessage.MaxTextBytes);
        var payload = WebMessage.Seal(PrivA, AToB(), 7, json);
        Assert.True(payload.Length <= WebMessage.MaxPayloadLength);
        Assert.Equal(text, WebMessage.ReadText(WebMessage.Open(PrivB, AToB(), payload)!)!.Text);
    }

    [Fact]
    public void ReadText_ReadsTheFieldsAndIgnoresUnknownOnes()
    {
        var text = WebMessage.ReadText("{\"text\":\"hi\",\"sentMs\":5,\"name\":\"Ann\",\"invite\":\"tok\",\"later\":{\"x\":1}}"u8);
        Assert.Equal(new WebText("hi", 5, "Ann", "tok"), text);
        Assert.Null(WebMessage.ReadText("{\"text\":\"hi\",\"sentMs\":5,\"name\":\"Ann\"}"u8)!.Invite);
    }

    [Fact]
    public void AReply_CarriesTheIdItAnswers_AndATextThatAnswersNothingLeavesItOut()
    {
        var json = Encoding.UTF8.GetString(ServicesJson.Serialize(new WebText("yes", 5, "Ann", ReplyId: 4000000001)));
        Assert.Equal("{\"text\":\"yes\",\"sentMs\":5,\"name\":\"Ann\",\"replyId\":4000000001}", json);
        Assert.Equal(4000000001u, WebMessage.ReadText(Encoding.UTF8.GetBytes(json))!.ReplyId);
        Assert.Equal(0u, WebMessage.ReadText("{\"text\":\"hi\",\"sentMs\":5,\"name\":\"Ann\"}"u8)!.ReplyId);
    }

    [Fact]
    public void AText_WithAPosition_WritesItAndATextWithoutOneIsUnchanged()
    {
        var json = Encoding.UTF8.GetString(ServicesJson.Serialize(new WebText("here", 5, "Ann", Position: new WebPosition(525000000, -134000000, 16, 1700000000))));
        Assert.Equal("{\"text\":\"here\",\"sentMs\":5,\"name\":\"Ann\",\"position\":{\"latitudeI\":525000000,\"longitudeI\":-134000000,\"precisionBits\":16,\"time\":1700000000}}", json);
        Assert.Equal(new WebPosition(525000000, -134000000, 16, 1700000000), WebMessage.ReadText(Encoding.UTF8.GetBytes(json))!.Position);
        Assert.Equal("{\"text\":\"hi\",\"sentMs\":5,\"name\":\"Ann\",\"invite\":\"t\",\"replyId\":9}", Encoding.UTF8.GetString(ServicesJson.Serialize(new WebText("hi", 5, "Ann", "t", 9))));
        Assert.Null(WebMessage.ReadText("{\"text\":\"hi\",\"sentMs\":5,\"name\":\"Ann\"}"u8)!.Position);
    }

    [Fact]
    public void AText_WithAPosition_SurvivesSealAndOpen()
    {
        var sent = new WebText("here", 5, "Ann", Position: new WebPosition(-10, 20, 32, 7));
        var payload = WebMessage.Seal(PrivA, AToB(), 7, ServicesJson.Serialize(sent));
        Assert.Equal(sent, WebMessage.ReadText(WebMessage.Open(PrivB, AToB(), payload)!));
    }

    [Theory]
    [InlineData(900_000_001, 0, 16, 1L)]
    [InlineData(-900_000_001, 0, 16, 1L)]
    [InlineData(0, 1_800_000_001, 16, 1L)]
    [InlineData(0, -1_800_000_001, 16, 1L)]
    [InlineData(1, 1, 0, 1L)]
    [InlineData(1, 1, 33, 1L)]
    [InlineData(1, 1, 16, 0L)]
    [InlineData(1, 1, 16, -5L)]
    public void ReadText_RefusesAPositionOutOfRange(int lat, int lon, int bits, long time)
        => Assert.Null(WebMessage.ReadText(ServicesJson.Serialize(new WebText("x", 5, "Ann", Position: new WebPosition(lat, lon, bits, time)))));

    [Theory]
    [InlineData(900_000_000, 1_800_000_000, 1, 1L)]
    [InlineData(-900_000_000, -1_800_000_000, 32, 1L)]
    [InlineData(0, 0, 16, 1L)]
    public void ReadText_AcceptsAPositionOnTheEdges(int lat, int lon, int bits, long time)
        => Assert.NotNull(WebMessage.ReadText(ServicesJson.Serialize(new WebText("x", 5, "Ann", Position: new WebPosition(lat, lon, bits, time)))));

    [Fact]
    public void ReadText_IgnoresUnknownFieldsInsideAPosition()
        => Assert.NotNull(WebMessage.ReadText("{\"text\":\"x\",\"sentMs\":5,\"name\":\"A\",\"position\":{\"latitudeI\":1,\"longitudeI\":1,\"precisionBits\":9,\"time\":3,\"alt\":4}}"u8));

    [Fact]
    public void WriteText_UsesCamelCaseAndLeavesAnAbsentInviteOut()
        => Assert.Equal("{\"text\":\"hi\",\"sentMs\":5,\"name\":\"Ann\"}", Encoding.UTF8.GetString(ServicesJson.Serialize(new WebText("hi", 5, "Ann"))));

    [Fact]
    public void ReadText_IsNullForBadContent()
    {
        Assert.Null(WebMessage.ReadText("not json"u8));
        Assert.Null(WebMessage.ReadText([]));
        Assert.Null(WebMessage.ReadText("{\"text\":\"\",\"sentMs\":5,\"name\":\"Ann\"}"u8));
        Assert.Null(WebMessage.ReadText("{\"sentMs\":5,\"name\":\"Ann\"}"u8));
        Assert.Null(WebMessage.ReadText("{\"text\":\"hi\",\"sentMs\":5}"u8));
        Assert.Null(WebMessage.ReadText("{\"text\":\"hi\",\"sentMs\":\"x\",\"name\":\"Ann\"}"u8));
    }

    [Fact]
    public void ReadText_CountsBytesNotCharacters()
    {
        string Json(string t) => ServicesJson.Serialize(new WebText(t, 1, "n")) is var b ? Encoding.UTF8.GetString(b) : "";
        Assert.NotNull(WebMessage.ReadText(Encoding.UTF8.GetBytes(Json(new string('a', WebMessage.MaxTextBytes)))));
        Assert.Null(WebMessage.ReadText(Encoding.UTF8.GetBytes(Json(new string('a', WebMessage.MaxTextBytes + 1)))));
        Assert.NotNull(WebMessage.ReadText(Encoding.UTF8.GetBytes(Json(new string('é', WebMessage.MaxTextBytes / 2)))));
        Assert.Null(WebMessage.ReadText(Encoding.UTF8.GetBytes(Json(new string('é', WebMessage.MaxTextBytes / 2 + 1)))));
    }

    [Fact]
    public void ReadMode_ReadsIdsAndIgnoresUnknownFields()
    {
        Assert.Equal(new[] { 1u, 4294967295u }, WebMessage.ReadMode("{\"ignored\":[1,4294967295],\"later\":true}"u8)!.Ignored);
        Assert.Empty(WebMessage.ReadMode("{\"ignored\":[]}"u8)!.Ignored);
        Assert.Equal("{\"ignored\":[3]}", Encoding.UTF8.GetString(ServicesJson.Serialize(new WebMode([3]))));
    }

    [Fact]
    public void ReadMode_IsNullForBadContent()
    {
        Assert.Null(WebMessage.ReadMode("not json"u8));
        Assert.Null(WebMessage.ReadMode("{}"u8));
        Assert.Null(WebMessage.ReadMode("{\"ignored\":[-1]}"u8));
        Assert.Null(WebMessage.ReadMode("{\"ignored\":[4294967296]}"u8));
        Assert.Null(WebMessage.ReadMode("{\"ignored\":\"x\"}"u8));
    }

    [Fact]
    public void ReadMode_AllowsFiftyIdsAndRefusesMore()
    {
        byte[] Ids(int n) => ServicesJson.Serialize(new WebMode(Enumerable.Range(1, n).Select(i => (uint)i).ToArray()));
        Assert.NotNull(WebMessage.ReadMode(Ids(WebMessage.MaxIgnoredIds)));
        Assert.Null(WebMessage.ReadMode(Ids(WebMessage.MaxIgnoredIds + 1)));
    }

    [Fact]
    public void ReadAck_ReadsOneToFiftyIds_IgnoresUnknownFields_AndRefusesTheRest()
    {
        static byte[] Ids(int n) => ServicesJson.Serialize(new WebAck(Enumerable.Range(1, n).Select(i => (uint)i).ToArray()));
        Assert.Equal("{\"ids\":[3]}", Encoding.UTF8.GetString(ServicesJson.Serialize(new WebAck([3]))));
        Assert.Equal(new[] { 1u, 4294967295u }, WebMessage.ReadAck("{\"ids\":[1,4294967295],\"later\":true}"u8)!.Ids);
        Assert.NotNull(WebMessage.ReadAck(Ids(WebMessage.MaxAckIds)));
        Assert.Null(WebMessage.ReadAck(Ids(WebMessage.MaxAckIds + 1)));
        Assert.Null(WebMessage.ReadAck(Ids(0)));
        Assert.Null(WebMessage.ReadAck("{}"u8));
        Assert.Null(WebMessage.ReadAck("{\"ids\":[-1]}"u8));
        Assert.Null(WebMessage.ReadAck("not json"u8));
    }

    [Fact]
    public void ReadReaction_ReadsOneEmojiOnAMessage_AndRefusesTheRest()
    {
        Assert.Equal("{\"replyId\":7,\"emoji\":\"\\uD83D\\uDC4D\",\"sentMs\":5}", Encoding.UTF8.GetString(ServicesJson.Serialize(new WebReaction(7, "👍", 5))));
        Assert.Equal(new WebReaction(4294967295, "👍", 5), WebMessage.ReadReaction(ServicesJson.Serialize(new WebReaction(4294967295, "👍", 5))));
        Assert.NotNull(WebMessage.ReadReaction("{\"replyId\":1,\"emoji\":\"👨‍👩‍👧‍👦\",\"later\":true}"u8)); // a family: one emoji, many code points
        Assert.NotNull(WebMessage.ReadReaction(ServicesJson.Serialize(new WebReaction(1, new string('a', WebMessage.MaxReactionBytes), 0))));
        Assert.Null(WebMessage.ReadReaction(ServicesJson.Serialize(new WebReaction(1, new string('a', WebMessage.MaxReactionBytes + 1), 0))));
        Assert.Null(WebMessage.ReadReaction(ServicesJson.Serialize(new WebReaction(0, "👍", 0)))); // names no message
        Assert.Null(WebMessage.ReadReaction(ServicesJson.Serialize(new WebReaction(1, "", 0))));
        Assert.Null(WebMessage.ReadReaction("{\"replyId\":1}"u8));
        Assert.Null(WebMessage.ReadReaction("not json"u8));
    }

    [Fact]
    public void NextBeforeMs_RidesTheHistoryPageWhenPresentAndIsLeftOutWhenNot()
    {
        var with = new HistoryPageResponse([], More: true, AsOfMs: 7, NextBeforeMs: 99);
        var json = Encoding.UTF8.GetString(ServicesJson.Serialize(with));
        Assert.Contains("\"nextBeforeMs\":99", json);
        Assert.Equal(99, ServicesJson.Deserialize<HistoryPageResponse>(Encoding.UTF8.GetBytes(json))!.NextBeforeMs);

        var without = Encoding.UTF8.GetString(ServicesJson.Serialize(new HistoryPageResponse([], false, 7)));
        Assert.DoesNotContain("nextBeforeMs", without);
        Assert.Null(ServicesJson.Deserialize<HistoryPageResponse>(Encoding.UTF8.GetBytes(without))!.NextBeforeMs);
    }
}
