using System.Text;
using Org.BouncyCastle.Math.EC.Rfc7748;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Shared.UnitTests;

/// <summary>The contract of <c>web/</c> (docs/conversation-modes-plan.md §5.3): the topic, the payload sealed between two people and the contents.</summary>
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

    private static readonly string ChannelId = new('c', 64);

    [Fact]
    public void ForMessage_MakesTheTopicAndItsParts()
    {
        var topic = WebTopic.ForMessage(WebTopic.Text, Convert.FromHexString(KeyB), Convert.FromHexString(KeyA));
        Assert.Equal($"web/1/dm/text/{KeyB}/{KeyA}", topic.Topic);
        Assert.True(topic.IsMessage);
        Assert.Equal(KeyB, topic.Address);
        Assert.Equal(Convert.FromHexString(KeyA), topic.FromKey);
        Assert.Equal(MeshNodeNumber.FromPublicKey(Convert.FromHexString(KeyB)), topic.ToNode);
        Assert.Equal(MeshNodeNumber.FromPublicKey(Convert.FromHexString(KeyA)), topic.FromNode);
    }

    [Fact]
    public void ForChannel_MakesTheTopicAndItsParts_AndHasNoRecipient()
    {
        var topic = WebTopic.ForChannel(WebTopic.Position, ChannelId, Convert.FromHexString(KeyA));
        Assert.Equal($"web/1/ch/pos/{ChannelId}/{KeyA}", topic.Topic);
        Assert.False(topic.IsMessage);
        Assert.Equal(ChannelId, topic.Address);
        Assert.Equal(MeshNodeNumber.FromPublicKey(Convert.FromHexString(KeyA)), topic.FromNode);
        Assert.Throws<InvalidOperationException>(() => topic.ToNode);
    }

    [Fact]
    public void TheBuilders_RefuseWhatTheRelayWouldRefuse()
    {
        var a = Convert.FromHexString(KeyA);
        var b = Convert.FromHexString(KeyB);
        Assert.Throws<ArgumentException>(() => WebTopic.ForMessage("ping", a, b));
        Assert.Throws<ArgumentException>(() => WebTopic.ForMessage(WebTopic.Position, a, b)); // a channel's kind
        Assert.Throws<ArgumentException>(() => WebTopic.ForMessage(WebTopic.Text, a[..31], b));
        Assert.Throws<ArgumentException>(() => WebTopic.ForMessage(WebTopic.Text, a, new byte[33]));
        Assert.Throws<ArgumentException>(() => WebTopic.ForMessage(WebTopic.Text, a, a));
        Assert.Throws<ArgumentException>(() => WebTopic.ForChannel(WebTopic.Ack, ChannelId, a)); // a message's kind
        Assert.Throws<ArgumentException>(() => WebTopic.ForChannel(WebTopic.Text, "+", a));
        Assert.Throws<ArgumentException>(() => WebTopic.ForChannel(WebTopic.Text, ChannelId.ToUpperInvariant(), a));
        Assert.Throws<ArgumentException>(() => WebTopic.ForChannel(WebTopic.Text, ChannelId, a[..31]));
    }

    [Fact]
    public void EveryKindOfEveryScope_RoundTrips()
    {
        var (a, b) = (Convert.FromHexString(KeyA), Convert.FromHexString(KeyB));
        Assert.Equal(["dm", "ch"], WebTopic.Scopes);
        Assert.Equal(["text", "react", "pos", "pin", "nodeinfo", "share"], WebTopic.KindsOf(WebTopic.Channel));
        Assert.Equal(["text", "ack", "react", "pin", "nodeinfo"], WebTopic.KindsOf(WebTopic.Message));
        Assert.Empty(WebTopic.KindsOf("xx"));
        Assert.Empty(WebTopic.KindsOf(null));
        foreach (var scope in WebTopic.Scopes)
            foreach (var kind in WebTopic.KindsOf(scope))
            {
                var topic = scope == WebTopic.Message ? WebTopic.ForMessage(kind, b, a) : WebTopic.ForChannel(kind, ChannelId, a);
                Assert.True(WebTopic.TryParse(topic.Topic, out var parsed));
                Assert.Equal(topic, parsed);
                Assert.True(WebTopic.IsKnown(scope, kind));
            }
    }

    [Fact]
    public void Filters_NameTheKeyInTheRightPlace()
    {
        var a = Convert.FromHexString(KeyA);
        Assert.Equal($"web/1/dm/+/{KeyA}/+", WebTopic.ToMeFilter(a));
        Assert.Equal($"web/1/dm/+/+/{KeyA}", WebTopic.FromMeFilter(a));
        Assert.Equal($"web/1/ch/+/{ChannelId}/+", WebTopic.ChannelFilter(ChannelId));
        Assert.Throws<ArgumentException>(() => WebTopic.ChannelFilter("+"));
        Assert.Equal("web/1/dm/text/#", WebTopic.ServiceFilter(WebTopic.Message, WebTopic.Text));
        Assert.Equal("web/1/ch/pin/#", WebTopic.ServiceFilter(WebTopic.Channel, WebTopic.Pin));
        Assert.Throws<ArgumentException>(() => WebTopic.ServiceFilter(WebTopic.Channel, WebTopic.Ack));
        Assert.True(WebTopic.IsServiceFilter("web/1/ch/pin/#"));
        foreach (var other in new[] { null, "", "web/#", "web/1/#", "web/1/ch/#", "web/1/+/text/#", "web/1/ch/+/#", "web/1/ch/ack/#", "web/1/text/#", WebTopic.ToMeFilter(a) })
            Assert.False(WebTopic.IsServiceFilter(other));
    }

    [Fact]
    public void AChannelFilter_NamesOneChannel()
    {
        Assert.True(WebTopic.TryParseChannelFilter(WebTopic.ChannelFilter(ChannelId), out var id));
        Assert.Equal(ChannelId, id);
        foreach (var other in new[] { null, "", "web/1/ch/+/+/+", "web/1/ch/#", $"web/1/ch/text/{ChannelId}/+", $"web/1/ch/+/{ChannelId}/{KeyA}", $"web/1/ch/+/{ChannelId}/#",
                     $"web/1/dm/+/{ChannelId}/+", $"web/1/ch/+/{ChannelId.ToUpperInvariant()}/+", $"web/1/ch/+/{ChannelId}/+/", $"web/2/ch/+/{ChannelId}/+" })
            Assert.False(WebTopic.TryParseChannelFilter(other, out _));
    }

    [Fact]
    public void AFilterOfOneScope_NeverMatchesATopicOfTheOther()
    {
        // The worst case: one key in every place.
        var (a, b) = (Convert.FromHexString(KeyA), Convert.FromHexString(KeyB));
        string[] ofMessages = [WebTopic.ToMeFilter(a), WebTopic.FromMeFilter(a), .. WebTopic.KindsOf(WebTopic.Message).Select(k => WebTopic.ServiceFilter(WebTopic.Message, k))];
        string[] ofChannels = [WebTopic.ChannelFilter(KeyA), .. WebTopic.KindsOf(WebTopic.Channel).Select(k => WebTopic.ServiceFilter(WebTopic.Channel, k))];
        var messages = WebTopic.KindsOf(WebTopic.Message).SelectMany(k => new[] { WebTopic.ForMessage(k, a, b).Topic, WebTopic.ForMessage(k, b, a).Topic }).ToArray();
        var channels = WebTopic.KindsOf(WebTopic.Channel).SelectMany(k => new[] { WebTopic.ForChannel(k, KeyA, a).Topic, WebTopic.ForChannel(k, KeyA, b).Topic }).ToArray();
        static bool Matches(string topic, string filter) => MQTTnet.MqttTopicFilterComparer.Compare(topic, filter) == MQTTnet.MqttTopicFilterCompareResult.IsMatch;
        foreach (var filter in ofMessages) { Assert.DoesNotContain(channels, t => Matches(t, filter)); Assert.Contains(messages, t => Matches(t, filter)); }
        foreach (var filter in ofChannels) { Assert.DoesNotContain(messages, t => Matches(t, filter)); Assert.Contains(channels, t => Matches(t, filter)); }
        Assert.DoesNotContain(messages.Concat(channels), t => Matches(t, "msh/#")); // what a radio subscribes to
    }

    public static TheoryData<string?, bool> Topics()
    {
        var data = new TheoryData<string?, bool>
        {
            { $"web/1/dm/text/{KeyB}/{KeyA}", true },
            { $"web/1/dm/ack/{KeyB}/{KeyA}", true },
            { $"web/1/dm/nodeinfo/{KeyB}/{KeyA}", true },
            { $"web/1/ch/text/{KeyB}/{KeyA}", true },
            { $"web/1/ch/pos/{KeyB}/{KeyA}", true },
            { $"web/1/ch/ack/{KeyB}/{KeyA}", false }, // no single recipient
            { $"web/1/dm/pos/{KeyB}/{KeyA}", false },
            { $"web/1/dm/mode/{KeyB}/{KeyA}", false }, // a kind there was before
            { $"web/1/text/{KeyB}/{KeyA}", false }, // five levels, the form before the scopes
            { $"web/1/xx/text/{KeyB}/{KeyA}", false },
            { $"web/1/dm/text/{KeyB.ToUpperInvariant()}/{KeyA}", false },
            { $"web/1/dm/text/{KeyB[..63]}/{KeyA}", false },
            { $"web/1/dm/text/{KeyB}0/{KeyA}", false },
            { $"web/1/dm/text/{KeyB}/{KeyA[..63]}", false },
            { $"web/1/dm/text/{KeyB[..63]}g/{KeyA}", false },
            { $"web/1/dm/photo/{KeyB}/{KeyA}", false },
            { $"web/1/ch/photo/{KeyB}/{KeyA}", false },
            { $"web/1/dm/text/{KeyA}/{KeyA}", false },
            { $"web/1/dm/text/{KeyB}/{KeyA}/", false },
            { $"web/1/dm/text/{KeyB}/{KeyA}/x", false },
            { $"/web/1/dm/text/{KeyB}/{KeyA}", false },
            { $"web/1/dm/text/+/{KeyA}", false },
            { $"web/1/ch/text/+/{KeyA}", false },
            { $"web/1/dm/text/{KeyB}/+", false },
            { $"web/1/dm/+/{KeyB}/{KeyA}", false },
            { $"web/1/+/text/{KeyB}/{KeyA}", false },
            { "web/1/dm/text/#", false },
            { $"web/2/dm/text/{KeyB}/{KeyA}", false },
            { $"web/1/dm/text/{KeyB}", false },
            { $"msh/1/dm/text/{KeyB}/{KeyA}", false },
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
    private static WebTopic AToB(string kind = WebTopic.Text) => WebTopic.ForMessage(kind, PubB, PubA);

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
        Assert.Null(WebMessage.Open(PrivB, AToB(WebTopic.Ack), payload));
        Assert.Null(WebMessage.Open(PrivB, WebTopic.ForMessage(WebTopic.Text, PubA, PubB), payload));
        var other = WebTopicTests.Public(WebTopicTests.Private(200));
        Assert.Null(WebMessage.Open(PrivB, WebTopic.ForMessage(WebTopic.Text, PubB, other), payload));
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
        var lowOrder = WebTopic.ForMessage(WebTopic.Text, new byte[32], PubA);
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

    // Computed apart from this code, with Node's crypto (OpenSSL): X25519, HKDF-SHA256 (no salt, the label), aes-256-ccm.
    [Fact]
    public void Seal_MatchesThePinnedVector()
    {
        var (alice, bob) = (Enumerable.Repeat((byte)0x11, 32).ToArray(), Enumerable.Repeat((byte)0x22, 32).ToArray());
        var topic = WebTopic.ForMessage(WebTopic.Text, WebTopicTests.Public(bob), WebTopicTests.Public(alice));
        Assert.Equal("web/1/dm/text/0faa684ed28867b97f4a6a2dee5df8ce974e76b7018e3f22a1c4cf2678570f20/7b4e909bbe7ffe44c465a220037d608ee35897d31ef972f07f74892cb0f73f13", topic.Topic);
        var nonce = Enumerable.Range(0xa0, 13).Select(i => (byte)i).ToArray();

        var payload = WebMessage.Seal(alice, topic, 0x01020304, Content, nonce);

        Assert.Equal("0104030201a0a1a2a3a4a5a6a7a8a9aaabac27517de8fa6a46add56b1d79820a04fb1fc59480de459c9d435ff35a39", Convert.ToHexStringLower(payload));
        Assert.Equal(Content, WebMessage.Open(bob, topic, payload));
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
        var json = ServicesJson.Serialize(new WebText(text, 1, new string('\0', WebMessage.MaxNameBytes), new string('\0', WebMessage.MaxShortNameBytes), "i"));
        Assert.True(json.Length > 6 * WebMessage.MaxTextBytes);
        var payload = WebMessage.Seal(PrivA, AToB(), 7, json);
        Assert.True(payload.Length <= WebMessage.MaxPayloadLength);
        Assert.Equal(text, WebMessage.ReadText(WebMessage.Open(PrivB, AToB(), payload)!)!.Text);
    }

    [Fact]
    public void ReadText_ReadsTheFieldsAndIgnoresUnknownOnes()
    {
        var text = WebMessage.ReadText("{\"text\":\"hi\",\"sentMs\":5,\"name\":\"Ann\",\"shortName\":\"AN\",\"invite\":\"tok\",\"later\":{\"x\":1}}"u8);
        Assert.Equal(new WebText("hi", 5, "Ann", "AN", "tok"), text);
        Assert.Null(WebMessage.ReadText("{\"text\":\"hi\",\"sentMs\":5,\"name\":\"Ann\",\"shortName\":\"AN\"}"u8)!.Invite);
    }

    [Fact]
    public void AReply_CarriesTheIdItAnswers_AndATextThatAnswersNothingLeavesItOut()
    {
        var json = Encoding.UTF8.GetString(ServicesJson.Serialize(new WebText("yes", 5, "Ann", "AN", ReplyId: 4000000001)));
        Assert.Equal("{\"text\":\"yes\",\"sentMs\":5,\"name\":\"Ann\",\"shortName\":\"AN\",\"replyId\":4000000001}", json);
        Assert.Equal(4000000001u, WebMessage.ReadText(Encoding.UTF8.GetBytes(json))!.ReplyId);
        Assert.Equal(0u, WebMessage.ReadText("{\"text\":\"hi\",\"sentMs\":5,\"name\":\"Ann\",\"shortName\":\"AN\"}"u8)!.ReplyId);
    }

    [Fact]
    public void AText_WithAPosition_WritesItAndATextWithoutOneIsUnchanged()
    {
        var json = Encoding.UTF8.GetString(ServicesJson.Serialize(new WebText("here", 5, "Ann", "AN", Position: new WebPosition(525000000, -134000000, 16, 1700000000))));
        Assert.Equal("{\"text\":\"here\",\"sentMs\":5,\"name\":\"Ann\",\"shortName\":\"AN\",\"position\":{\"latitudeI\":525000000,\"longitudeI\":-134000000,\"precisionBits\":16,\"time\":1700000000}}", json);
        Assert.Equal(new WebPosition(525000000, -134000000, 16, 1700000000), WebMessage.ReadText(Encoding.UTF8.GetBytes(json))!.Position);
        Assert.Equal("{\"text\":\"hi\",\"sentMs\":5,\"name\":\"Ann\",\"shortName\":\"AN\",\"invite\":\"t\",\"replyId\":9}", Encoding.UTF8.GetString(ServicesJson.Serialize(new WebText("hi", 5, "Ann", "AN", "t", 9))));
        Assert.Null(WebMessage.ReadText("{\"text\":\"hi\",\"sentMs\":5,\"name\":\"Ann\",\"shortName\":\"AN\"}"u8)!.Position);
    }

    [Fact]
    public void AText_WithAPosition_SurvivesSealAndOpen()
    {
        var sent = new WebText("here", 5, "Ann", "AN", Position: new WebPosition(-10, 20, 32, 7));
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
        => Assert.Null(WebMessage.ReadText(ServicesJson.Serialize(new WebText("x", 5, "Ann", "AN", Position: new WebPosition(lat, lon, bits, time)))));

    [Theory]
    [InlineData(900_000_000, 1_800_000_000, 1, 1L)]
    [InlineData(-900_000_000, -1_800_000_000, 32, 1L)]
    [InlineData(0, 0, 16, 1L)]
    public void ReadText_AcceptsAPositionOnTheEdges(int lat, int lon, int bits, long time)
        => Assert.NotNull(WebMessage.ReadText(ServicesJson.Serialize(new WebText("x", 5, "Ann", "AN", Position: new WebPosition(lat, lon, bits, time)))));

    [Fact]
    public void ReadText_IgnoresUnknownFieldsInsideAPosition()
        => Assert.NotNull(WebMessage.ReadText("{\"text\":\"x\",\"sentMs\":5,\"name\":\"A\",\"shortName\":\"A\",\"position\":{\"latitudeI\":1,\"longitudeI\":1,\"precisionBits\":9,\"time\":3,\"alt\":4}}"u8));

    [Fact]
    public void WriteText_UsesCamelCaseAndLeavesAnAbsentInviteOut()
        => Assert.Equal("{\"text\":\"hi\",\"sentMs\":5,\"name\":\"Ann\",\"shortName\":\"AN\"}", Encoding.UTF8.GetString(ServicesJson.Serialize(new WebText("hi", 5, "Ann", "AN"))));

    [Fact]
    public void ReadText_IsNullForBadContent()
    {
        Assert.Null(WebMessage.ReadText("not json"u8));
        Assert.Null(WebMessage.ReadText([]));
        Assert.Null(WebMessage.ReadText("{\"text\":\"\",\"sentMs\":5,\"name\":\"Ann\",\"shortName\":\"AN\"}"u8));
        Assert.Null(WebMessage.ReadText("{\"text\":\"hi\",\"sentMs\":5,\"shortName\":\"AN\"}"u8));
        Assert.Null(WebMessage.ReadText("{\"text\":\"hi\",\"sentMs\":5,\"name\":\"Ann\"}"u8));
        Assert.Null(WebMessage.ReadText("{\"sentMs\":5,\"name\":\"Ann\",\"shortName\":\"AN\"}"u8));
        Assert.Null(WebMessage.ReadText("{\"text\":\"hi\",\"sentMs\":5}"u8));
        Assert.Null(WebMessage.ReadText("{\"text\":\"hi\",\"sentMs\":\"x\",\"name\":\"Ann\",\"shortName\":\"AN\"}"u8));
    }

    [Fact]
    public void ReadText_CountsBytesNotCharacters()
    {
        string Json(string t) => ServicesJson.Serialize(new WebText(t, 1, "n", "n")) is var b ? Encoding.UTF8.GetString(b) : "";
        Assert.NotNull(WebMessage.ReadText(Encoding.UTF8.GetBytes(Json(new string('a', WebMessage.MaxTextBytes)))));
        Assert.Null(WebMessage.ReadText(Encoding.UTF8.GetBytes(Json(new string('a', WebMessage.MaxTextBytes + 1)))));
        Assert.NotNull(WebMessage.ReadText(Encoding.UTF8.GetBytes(Json(new string('é', WebMessage.MaxTextBytes / 2)))));
        Assert.Null(WebMessage.ReadText(Encoding.UTF8.GetBytes(Json(new string('é', WebMessage.MaxTextBytes / 2 + 1)))));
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
        Assert.Equal("{\"replyId\":7,\"emoji\":\"\\uD83D\\uDC4D\",\"sentMs\":5,\"name\":\"Ann\",\"shortName\":\"AN\"}", Encoding.UTF8.GetString(ServicesJson.Serialize(new WebReaction(7, "👍", 5, "Ann", "AN"))));
        Assert.Equal(new WebReaction(4294967295, "👍", 5, "Ann", "AN"), WebMessage.ReadReaction(ServicesJson.Serialize(new WebReaction(4294967295, "👍", 5, "Ann", "AN"))));
        Assert.NotNull(WebMessage.ReadReaction("{\"replyId\":1,\"emoji\":\"👨‍👩‍👧‍👦\",\"name\":\"Ann\",\"shortName\":\"AN\",\"later\":true}"u8)); // a family: one emoji, many code points
        Assert.NotNull(WebMessage.ReadReaction(ServicesJson.Serialize(new WebReaction(1, new string('a', WebMessage.MaxReactionBytes), 0, "Ann", "AN"))));
        Assert.Null(WebMessage.ReadReaction(ServicesJson.Serialize(new WebReaction(1, new string('a', WebMessage.MaxReactionBytes + 1), 0, "Ann", "AN"))));
        Assert.Null(WebMessage.ReadReaction(ServicesJson.Serialize(new WebReaction(0, "👍", 0, "Ann", "AN")))); // names no message
        Assert.Null(WebMessage.ReadReaction(ServicesJson.Serialize(new WebReaction(1, "", 0, "Ann", "AN"))));
        Assert.Null(WebMessage.ReadReaction("{\"replyId\":1,\"name\":\"Ann\",\"shortName\":\"AN\"}"u8));
        Assert.Null(WebMessage.ReadReaction("not json"u8));
    }

    [Fact]
    public void Names_AreMeshtasticsLongest_InEveryContent()
    {
        string N(int bytes) => new('n', bytes);
        var place = new WebPosition(1, 1, 16, 1);
        foreach (var (name, shortName, good) in new[] { (N(39), N(4), true), ("", "", true), (N(40), N(4), false), (N(39), N(5), false), (new string('é', 20), "", false), (null!, "", false), ("", null!, false) })
        {
            Assert.Equal(good, WebMessage.ReadText(ServicesJson.Serialize(new WebText("x", 1, name, shortName))) is not null);
            Assert.Equal(good, WebMessage.ReadReaction(ServicesJson.Serialize(new WebReaction(1, "👍", 1, name, shortName))) is not null);
            Assert.Equal(good, WebMessage.ReadLocation(ServicesJson.Serialize(new WebLocation(place, name, shortName))) is not null);
            Assert.Equal(good, WebMessage.ReadPin(ServicesJson.Serialize(new WebPin(1, 1, 1, 9, 0, "t", "m", 0, 1, name, shortName))) is not null);
        }
    }

    [Fact]
    public void ALocation_RoundTrips_AndOneOutOfRangeOrWithoutAPlaceDoesNotRead()
    {
        var location = new WebLocation(new WebPosition(525000000, -134000000, 13, 1700000000), "Ann", "AN");
        Assert.Equal("{\"position\":{\"latitudeI\":525000000,\"longitudeI\":-134000000,\"precisionBits\":13,\"time\":1700000000},\"name\":\"Ann\",\"shortName\":\"AN\"}", Encoding.UTF8.GetString(ServicesJson.Serialize(location)));
        Assert.Equal(location, WebMessage.ReadLocation(ServicesJson.Serialize(location)));
        Assert.Null(WebMessage.ReadLocation(ServicesJson.Serialize(location with { Position = location.Position with { LatitudeI = 900_000_001 } })));
        Assert.Null(WebMessage.ReadLocation(ServicesJson.Serialize(location with { Position = location.Position with { PrecisionBits = 0 } })));
        Assert.Null(WebMessage.ReadLocation("{\"name\":\"Ann\",\"shortName\":\"AN\"}"u8));
        Assert.Null(WebMessage.ReadLocation("not json"u8));
    }

    [Fact]
    public void APin_RoundTrips_WithMeshtasticsLimits()
    {
        var pin = new WebPin(7, 525000000, -134000000, int.MaxValue, 0xa1b2c3d4, new string('t', 29), new string('m', 99), 0x1F4CD, 5, "Ann", "AN");
        Assert.Equal(pin, WebMessage.ReadPin(ServicesJson.Serialize(pin)));
        Assert.NotNull(WebMessage.ReadPin(ServicesJson.Serialize(pin with { Expire = 1 }))); // a deletion
        foreach (var bad in new[] { pin with { PinId = 0 }, pin with { Expire = 0 }, pin with { LongitudeI = 1_800_000_001 }, pin with { Title = new string('t', 30) },
                     pin with { Message = new string('m', 100) }, pin with { Title = null! }, pin with { Message = null! } })
            Assert.Null(WebMessage.ReadPin(ServicesJson.Serialize(bad)));
        Assert.Null(WebMessage.ReadPin("not json"u8));
    }

    [Fact]
    public void TheLimits_AreTheMeshs()
    {
        Assert.Equal(MeshTopic.MaxPayloadLength, WebMessage.MaxPayloadLength);
        Assert.Equal(200, WebMessage.MaxTextBytes);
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
