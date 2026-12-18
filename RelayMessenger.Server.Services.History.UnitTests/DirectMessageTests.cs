using System.Buffers.Binary;
using Moq;
using Org.BouncyCastle.Crypto.Parameters;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>Direct messages (<c>web/</c>) in History: kept as part of their DM, given only to the two keys in the topic.</summary>
public sealed class DirectMessageTests
{
    /// <summary>A person by a real key, so that its node number is the key's.</summary>
    private sealed record Web(byte[] PublicKey)
    {
        public string Key => Convert.ToBase64String(PublicKey);
        public uint Node => MeshNodeNumber.FromPublicKey(PublicKey);
        public HistoryCaller Caller => new(Key, Node);

        public static Web Random() => FromPrivate(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

        public static Web FromPrivate(byte[] priv) => new(new X25519PrivateKeyParameters(priv, 0).GeneratePublicKey().GetEncoded());
    }

    // Two keys with one node number (the relay's tests pin the same ones).
    private static readonly Web SameNodeOne = Web.FromPrivate(Convert.FromHexString("780a41c347baaec0561cd66f317f20e2a7c66d5b5bf19dc8b853048594e91575"));
    private static readonly Web SameNodeTwo = Web.FromPrivate(Convert.FromHexString("98879972d26e005c16d28548f9452bd25bdb57f60e3a3969c4c78969620c6570"));

    private static readonly Web Alice = Web.Random();
    private static readonly Web Bob = Web.Random();
    private static readonly Web Carol = Web.Random();

    private static byte[] Payload(uint id, int length = 60)
    {
        var bytes = new byte[length];
        bytes[0] = WebMessage.Version;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(1), id);
        return bytes;
    }

    private static Task FeedAsync(HistoryFixture f, string kind, Web to, Web from, uint id, long at, string source = RelayProperties.SourceWebProven, string? key = null, byte[]? payload = null)
        => f.FeedAsync(WebTopic.Build(kind, to.PublicKey, from.PublicKey).Topic, payload ?? Payload(id), HistoryFixture.Props(source, at, key ?? from.Key));

    private static async Task<HistoryFixture> LeasedAsync(Web a, Web b)
    {
        var f = new HistoryFixture();
        Assert.True((await f.Service.AddLeaseAsync(a.Caller, KeyedConversationId.Direct(a.Node, b.Node).ToString())).IsOk);
        return f;
    }

    private static async Task<IReadOnlyList<StoredPacket>> StoredAsync(HistoryFixture f, Web a, Web b)
        => (await f.Repository.GetPageAsync([new PageSource(ConversationId.Direct(a.Node, b.Node), 0)], null, 500)).Packets;

    private static async Task<HistoryPageResponse> PageAsync(HistoryFixture f, Web who, Web a, Web b, long? before = null, int limit = 500)
    {
        var page = await f.Service.PageAsync(who.Caller, new HistoryPageRequest([new PageConversation(KeyedConversationId.Direct(a.Node, b.Node).ToString())], 0, before, limit));
        Assert.True(page.IsOk);
        return page.Value;
    }

    [Fact]
    public async Task ATextAndAMode_AreStoredAndPagedAsPartOfTheirDm()
    {
        var f = await LeasedAsync(Alice, Bob);
        await FeedAsync(f, WebTopic.Text, Bob, Alice, id: 11, at: 100);
        await FeedAsync(f, WebTopic.Mode, Alice, Bob, id: 12, at: 200);

        var stored = await StoredAsync(f, Alice, Bob);
        Assert.Equal([(Bob.Node, 12u, 200L), (Alice.Node, 11u, 100L)], stored.Select(p => (p.From, p.Id, p.RelayTimeMs)));
        Assert.All(stored, p => Assert.Equal(ConversationId.Direct(Alice.Node, Bob.Node), p.Bucket));

        foreach (var member in new[] { Alice, Bob })
        {
            var page = await PageAsync(f, member, Alice, Bob);
            Assert.Equal(["web/1/mode/" + Convert.ToHexStringLower(Alice.PublicKey) + "/" + Convert.ToHexStringLower(Bob.PublicKey),
                "web/1/text/" + Convert.ToHexStringLower(Bob.PublicKey) + "/" + Convert.ToHexStringLower(Alice.PublicKey)], page.Packets.Select(p => p.Topic));
            Assert.Equal([200L, 100L], page.Packets.Select(p => p.RelayTimeMs));
        }
    }

    [Fact]
    public async Task AnAck_OfAKeptDm_IsStoredOnce_AndPagedToBothKeysOnly()
    {
        var f = await LeasedAsync(Alice, Bob);
        await FeedAsync(f, WebTopic.Ack, Alice, Bob, id: 21, at: 100);
        await FeedAsync(f, WebTopic.Ack, Alice, Bob, id: 21, at: 101);
        Assert.Single(await StoredAsync(f, Alice, Bob));

        var ackTopic = "web/1/ack/" + Convert.ToHexStringLower(Alice.PublicKey) + "/" + Convert.ToHexStringLower(Bob.PublicKey);
        foreach (var member in new[] { Alice, Bob })
            Assert.Equal([ackTopic], (await PageAsync(f, member, Alice, Bob)).Packets.Select(p => p.Topic));
        var third = await f.Service.PageAsync(Carol.Caller, new HistoryPageRequest([new PageConversation(KeyedConversationId.Direct(Alice.Node, Bob.Node).ToString())], 0, null, 500));
        Assert.False(third.IsOk);
    }

    [Fact]
    public async Task AReaction_OfAKeptDm_IsStoredOnce_AndPagedToBothKeysOnly()
    {
        var f = await LeasedAsync(Alice, Bob);
        await FeedAsync(f, WebTopic.React, Alice, Bob, id: 31, at: 100);
        await FeedAsync(f, WebTopic.React, Alice, Bob, id: 31, at: 101);
        Assert.Single(await StoredAsync(f, Alice, Bob));

        var reactTopic = "web/1/react/" + Convert.ToHexStringLower(Alice.PublicKey) + "/" + Convert.ToHexStringLower(Bob.PublicKey);
        foreach (var member in new[] { Alice, Bob })
            Assert.Equal([reactTopic], (await PageAsync(f, member, Alice, Bob)).Packets.Select(p => p.Topic));
        var third = await f.Service.PageAsync(Carol.Caller, new HistoryPageRequest([new PageConversation(KeyedConversationId.Direct(Alice.Node, Bob.Node).ToString())], 0, null, 500));
        Assert.False(third.IsOk);
    }

    [Fact]
    public async Task AnAck_ToAKeyWithTheSameNodeNumberAsAMember_IsNotPagedToIt()
    {
        var f = await LeasedAsync(SameNodeOne, Bob);
        await FeedAsync(f, WebTopic.Ack, SameNodeOne, Bob, id: 1, at: 100);
        Assert.True((await f.Service.AddLeaseAsync(SameNodeTwo.Caller, KeyedConversationId.Direct(SameNodeTwo.Node, Bob.Node).ToString())).IsOk);

        Assert.Single((await PageAsync(f, SameNodeOne, SameNodeOne, Bob)).Packets);
        Assert.Empty((await PageAsync(f, SameNodeTwo, SameNodeTwo, Bob)).Packets);
    }

    [Fact]
    public async Task AnAck_OfADmNobodyLeased_IsNotStored()
    {
        var f = new HistoryFixture();
        await FeedAsync(f, WebTopic.Ack, Alice, Bob, id: 1, at: 100);
        Assert.Empty(await StoredAsync(f, Alice, Bob));
    }

    [Fact]
    public async Task AnAck_ThatIsNotFromAProvenSessionUnderItsOwnKey_IsNotStored()
    {
        var f = await LeasedAsync(Alice, Bob);
        await FeedAsync(f, WebTopic.Ack, Alice, Bob, id: 1, at: 100, source: RelayProperties.SourceWeb);
        await FeedAsync(f, WebTopic.Ack, Alice, Bob, id: 2, at: 101, key: Carol.Key);
        Assert.Empty(await StoredAsync(f, Alice, Bob));
    }

    [Fact]
    public async Task ADirectMessage_OfADmNobodyLeased_IsNotStored()
    {
        var f = new HistoryFixture();
        await FeedAsync(f, WebTopic.Text, Bob, Alice, id: 1, at: 100);
        Assert.Empty(await StoredAsync(f, Alice, Bob));
    }

    [Fact]
    public async Task ADirectMessage_ThatIsNotFromAProvenSessionUnderItsOwnKey_IsNotStored()
    {
        var f = await LeasedAsync(Alice, Bob);
        await FeedAsync(f, WebTopic.Text, Bob, Alice, id: 1, at: 100, source: RelayProperties.SourceWeb);                 // unproven
        await FeedAsync(f, WebTopic.Text, Bob, Alice, id: 2, at: 101, source: RelayProperties.SourceRadio);               // a radio has no web/ topic
        await FeedAsync(f, WebTopic.Text, Bob, Alice, id: 3, at: 102, key: Carol.Key);                                    // stamped with another key
        await f.FeedAsync(WebTopic.Build(WebTopic.Text, Bob.PublicKey, Alice.PublicKey).Topic, Payload(4),
            new Dictionary<string, string> { [RelayProperties.Source] = RelayProperties.SourceWebProven, [RelayProperties.Time] = "103" }); // no key
        await FeedAsync(f, WebTopic.Text, Bob, Alice, id: 5, at: 104, key: Bob.Key);                                      // the recipient's key, not the sender's
        Assert.Empty(await StoredAsync(f, Alice, Bob));
    }

    [Fact]
    public async Task ADirectMessage_WithoutAnIdOrOfAnotherKindOrTopic_IsNotStored()
    {
        var f = await LeasedAsync(Alice, Bob);
        await FeedAsync(f, WebTopic.Text, Bob, Alice, id: 1, at: 100, payload: [WebMessage.Version, 1, 2]);       // too short to hold an id
        await FeedAsync(f, WebTopic.Text, Bob, Alice, id: 2, at: 101, payload: Payload(2).Select((b, i) => i == 0 ? (byte)9 : b).ToArray()); // unknown version
        await f.FeedAsync($"web/1/text/{Convert.ToHexStringLower(Bob.PublicKey)}/#", Payload(4), HistoryFixture.Props(RelayProperties.SourceWebProven, 103, Alice.Key));
        await f.FeedAsync($"web/2/text/{Convert.ToHexStringLower(Bob.PublicKey)}/{Convert.ToHexStringLower(Alice.PublicKey)}", Payload(5), HistoryFixture.Props(RelayProperties.SourceWebProven, 104, Alice.Key));
        Assert.Empty(await StoredAsync(f, Alice, Bob));
    }

    [Fact]
    public async Task TwoKeysWithOneNodeNumber_AreNotADm()
    {
        var f = new HistoryFixture();
        Assert.Equal(SameNodeOne.Node, SameNodeTwo.Node);
        Assert.True((await f.Service.AddLeaseAsync(SameNodeOne.Caller, KeyedConversationId.Direct(SameNodeOne.Node, Bob.Node).ToString())).IsOk);
        await FeedAsync(f, WebTopic.Text, SameNodeTwo, SameNodeOne, id: 1, at: 100);
        Assert.Empty((await f.Repository.GetUsageAsync()).Buckets);
    }

    [Fact]
    public async Task ADirectMessage_ForAnUnusableNodeNumber_IsNotStored()
    {
        var f = new HistoryFixture();
        // A key whose node number is 2, one of the reserved numbers (found once by solving the CRC; the topic does not check a key's curve).
        var reserved = new Web(Convert.FromHexString("07070707070707070707070707070707070707070707070707070707f62e8eed"));
        Assert.False(MeshNodeNumber.IsUsable(reserved.Node));
        Assert.True((await f.Service.AddLeaseAsync(Alice.Caller, KeyedConversationId.Direct(Alice.Node, Bob.Node).ToString())).IsOk);
        await FeedAsync(f, WebTopic.Text, Alice, reserved, id: 1, at: 100);
        Assert.Empty((await f.Repository.GetUsageAsync()).Buckets);
    }

    [Fact]
    public async Task ADirectMessage_SentAgain_IsStoredOnce()
    {
        var f = await LeasedAsync(Alice, Bob);
        await FeedAsync(f, WebTopic.Text, Bob, Alice, id: 7, at: 100);
        await FeedAsync(f, WebTopic.Text, Bob, Alice, id: 7, at: 101);
        Assert.Single(await StoredAsync(f, Alice, Bob));
    }

    [Fact]
    public async Task ADirectMessage_IsTrustedWhenItsSenderKeyIsApproved()
    {
        var f = await LeasedAsync(Alice, Bob);
        f.Trusted.Setup(t => t.GetTrustAsync(Alice.Key, It.IsAny<CancellationToken>())).ReturnsAsync(TrustLevel.Approved);
        await FeedAsync(f, WebTopic.Text, Bob, Alice, id: 1, at: 100);
        await FeedAsync(f, WebTopic.Text, Alice, Bob, id: 2, at: 101);
        Assert.Equal([(1u, true), (2u, false)], (await StoredAsync(f, Alice, Bob)).OrderBy(p => p.Id).Select(p => (p.Id, p.Trusted)));
    }

    [Fact]
    public async Task AKeyWithTheSameNodeNumberAsAMember_GetsNoDirectMessage_ButTheMemberDoes()
    {
        var f = await LeasedAsync(SameNodeOne, Bob);
        await FeedAsync(f, WebTopic.Text, Bob, SameNodeOne, id: 1, at: 100);
        await FeedAsync(f, WebTopic.Mode, SameNodeOne, Bob, id: 2, at: 101);
        Assert.True((await f.Service.AddLeaseAsync(SameNodeTwo.Caller, KeyedConversationId.Direct(SameNodeTwo.Node, Bob.Node).ToString())).IsOk);

        Assert.Equal(2, (await PageAsync(f, SameNodeOne, SameNodeOne, Bob)).Packets.Length);
        Assert.Equal(2, (await PageAsync(f, Bob, SameNodeOne, Bob)).Packets.Length);
        Assert.Empty((await PageAsync(f, SameNodeTwo, SameNodeTwo, Bob)).Packets);
    }

    [Fact]
    public async Task APageBehind500PacketsTheTokenMayNotHave_SaysWhereToGoOn_WithOneReadOfTheStore()
    {
        var f = await LeasedAsync(SameNodeOne, Bob);
        for (uint i = 1; i <= 501; i++) await FeedAsync(f, WebTopic.Text, Bob, SameNodeOne, id: i, at: 1_000 + i);
        Assert.True((await f.Service.AddLeaseAsync(SameNodeTwo.Caller, KeyedConversationId.Direct(SameNodeTwo.Node, Bob.Node).ToString())).IsOk);

        var reads = f.Flaky.PageReads;
        var page = await PageAsync(f, SameNodeTwo, SameNodeTwo, Bob);
        Assert.Equal(1, f.Flaky.PageReads - reads);
        Assert.Empty(page.Packets);
        Assert.True(page.More);
        Assert.Equal(1_001, page.NextBeforeMs); // 500 read, newest first: 1_501 down to 1_002

        // Going on from there reads the last packet, which the token may not have either, and the answer ends.
        var last = await PageAsync(f, SameNodeTwo, SameNodeTwo, Bob, before: page.NextBeforeMs);
        Assert.Empty(last.Packets);
        Assert.False(last.More);
        Assert.Null(last.NextBeforeMs);
    }

    [Fact]
    public async Task NextBeforeMs_IsTheOldestRelayTimeRead_MinusOne_OnlyWhileMoreIsToCome()
    {
        var f = await LeasedAsync(Alice, Bob);
        for (uint i = 1; i <= 5; i++) await FeedAsync(f, WebTopic.Text, Bob, Alice, id: i, at: i * 10);

        var cut = await PageAsync(f, Alice, Alice, Bob, limit: 2);
        Assert.Equal([50L, 40L], cut.Packets.Select(p => p.RelayTimeMs));
        Assert.Equal(39, cut.NextBeforeMs);

        var all = await PageAsync(f, Alice, Alice, Bob, limit: 5);
        Assert.False(all.More);
        Assert.Null(all.NextBeforeMs);
    }

    [Fact]
    public async Task AMeshPacket_IsStillServedByItsNodeAlone()
    {
        var f = new HistoryFixture();
        var dm = KeyedConversationId.Direct(Alice.Node, Bob.Node);
        Assert.True((await f.Service.AddLeaseAsync(Alice.Caller, dm.ToString())).IsOk);
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 1, at: 100);
        await FeedAsync(f, WebTopic.Text, Bob, Alice, id: 2, at: 200);

        Assert.Equal(2, (await PageAsync(f, Alice, Alice, Bob)).Packets.Length);
        Assert.Equal(["msh/US/2/e/PKI/!gate"], (await PageAsync(f, Bob, Alice, Bob)).Packets.Where(p => p.Topic.StartsWith("msh/")).Select(p => p.Topic));
        var carol = Carol.Caller with { Node = Alice.Node }; // a token whose node is in the pair, but whose key is not a member
        var page = await f.Service.PageAsync(carol, new HistoryPageRequest([new PageConversation(dm.ToString())], 0, null, 500));
        Assert.Equal(["msh/US/2/e/PKI/!gate"], page.Value!.Packets.Select(p => p.Topic));
    }
}
