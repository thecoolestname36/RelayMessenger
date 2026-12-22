using System.Buffers.Binary;
using Moq;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>Direct messages (<c>web/</c>) in History: kept as part of their DM, given only to the two keys in the topic.</summary>
public sealed class DirectMessageTests
{
    // Two keys with one node number (the relay's tests pin the same ones).
    private static readonly Person SameNodeOne = Person.FromPrivate(Convert.FromHexString("780a41c347baaec0561cd66f317f20e2a7c66d5b5bf19dc8b853048594e91575"));
    private static readonly Person SameNodeTwo = Person.FromPrivate(Convert.FromHexString("98879972d26e005c16d28548f9452bd25bdb57f60e3a3969c4c78969620c6570"));

    private static readonly Person Alice = Person.New();
    private static readonly Person Bob = Person.New();
    private static readonly Person Carol = Person.New();

    private static byte[] Payload(uint id, int length = 60)
    {
        var bytes = new byte[length];
        bytes[0] = WebMessage.Version;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(1), id);
        return bytes;
    }

    private static Task FeedAsync(HistoryFixture f, string kind, Person to, Person from, uint id, long at, string source = RelayProperties.SourceWebProven, string? key = null, byte[]? payload = null)
        => f.FeedAsync(WebTopic.Build(kind, to.PublicKey, from.PublicKey).Topic, payload ?? Payload(id), HistoryFixture.Props(source, at, key ?? from.Key));

    private static async Task<HistoryFixture> LeasedAsync(Person a, Person b)
    {
        var f = new HistoryFixture();
        Assert.True((await f.Service.AddLeaseAsync(a.Caller, Chans.Lease(a, Person.Dm(a, b)))).IsOk);
        return f;
    }

    private static async Task<IReadOnlyList<StoredPacket>> StoredAsync(HistoryFixture f, Person a, Person b)
        => (await f.Repository.GetPageAsync([new PageSource(Person.Dm(a, b).Bucket, 0)], null, 500)).Packets;

    private static async Task<HistoryPageResponse> PageAsync(HistoryFixture f, Person who, Person a, Person b, long? before = null, int limit = 500)
    {
        var page = await f.Service.PageAsync(who.Caller, new HistoryPageRequest([Chans.Page(who, Person.Dm(a, b))], 0, before, limit));
        Assert.True(page.IsOk);
        return page.Value;
    }

    [Fact]
    public async Task ADirectMessage_IsFiledUnderItsTopicsKeys()
    {
        var f = await LeasedAsync(Alice, Bob);
        await FeedAsync(f, WebTopic.Text, Bob, Alice, id: 11, at: 100);
        await FeedAsync(f, WebTopic.Mode, Alice, Bob, id: 12, at: 200);

        var stored = await StoredAsync(f, Alice, Bob);
        Assert.Equal([(Bob.Node, 12u, 200L), (Alice.Node, 11u, 100L)], stored.Select(p => (p.From, p.Id, p.RelayTimeMs)));
        Assert.All(stored, p => Assert.Equal(ConversationId.DirectKeys(Alice.PublicKey, Bob.PublicKey), p.Bucket));
        Assert.Empty((await f.Repository.GetPageAsync([new PageSource(Person.Dm(Alice, Bob).Bucket.NodeBucket!, 0)], null, 500)).Packets);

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
        var third = await f.Service.PageAsync(Carol.Caller, new HistoryPageRequest([new PageConversation(Person.Dm(Alice, Bob).ToString())], 0, null, 500));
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
        var third = await f.Service.PageAsync(Carol.Caller, new HistoryPageRequest([new PageConversation(Person.Dm(Alice, Bob).ToString())], 0, null, 500));
        Assert.False(third.IsOk);
    }

    [Fact]
    public async Task AThirdKeyWithAPartysNodeNumber_PagesNothingOfAWebDm()
    {
        var f = await LeasedAsync(SameNodeOne, Bob);
        await FeedAsync(f, WebTopic.Text, Bob, SameNodeOne, id: 1, at: 100);
        await FeedAsync(f, WebTopic.Ack, SameNodeOne, Bob, id: 2, at: 101);
        Assert.True((await f.Service.AddLeaseAsync(SameNodeTwo.Caller, Chans.Lease(SameNodeTwo, Person.Dm(SameNodeTwo, Bob)))).IsOk);

        Assert.Equal(2, (await PageAsync(f, SameNodeOne, SameNodeOne, Bob)).Packets.Length);
        Assert.Equal(2, (await PageAsync(f, Bob, SameNodeOne, Bob)).Packets.Length);
        // its own DM with Bob has another key pair, so nothing of the first one is in it
        Assert.Empty((await PageAsync(f, SameNodeTwo, SameNodeTwo, Bob)).Packets);
        // and it cannot name the first one: the key is not in the id
        var refused = await f.Service.PageAsync(SameNodeTwo.Caller, new HistoryPageRequest([new PageConversation(Person.Dm(SameNodeOne, Bob).ToString())], 0, null, 500));
        Assert.Equal((403, ServicesErrors.Forbidden), (refused.Failure!.Status, refused.Failure.Code));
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
        Assert.Throws<ArgumentException>(() => Person.Dm(SameNodeOne, SameNodeTwo));
        Assert.True((await f.Service.AddLeaseAsync(SameNodeOne.Caller, Chans.Lease(SameNodeOne, Person.Dm(SameNodeOne, Bob)))).IsOk);
        await FeedAsync(f, WebTopic.Text, SameNodeTwo, SameNodeOne, id: 1, at: 100);
        Assert.Empty((await f.Repository.GetUsageAsync()).Buckets);
    }

    [Fact]
    public async Task ADirectMessage_ForAnUnusableNodeNumber_IsNotStored()
    {
        var f = new HistoryFixture();
        // A key whose node number is 2, one of the reserved numbers (found once by solving the CRC; the topic does not check a key's curve).
        var reserved = new Person(Convert.FromHexString("07070707070707070707070707070707070707070707070707070707f62e8eed"));
        Assert.False(MeshNodeNumber.IsUsable(reserved.Node));
        Assert.True((await f.Service.AddLeaseAsync(Alice.Caller, Chans.Lease(Alice, Person.Dm(Alice, Bob)))).IsOk);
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
    public async Task ADmsPage_ReadsItsKeyBucketAndItsNodeBucket()
    {
        var f = new HistoryFixture();
        var dm = Person.Dm(Alice, Bob);
        Assert.True((await f.Service.AddLeaseAsync(Alice.Caller, Chans.Lease(Alice, dm))).IsOk);
        await f.FeedDirectAsync(Alice.Node, Bob.Node, 1, at: 100);                 // a radio's: the node pair
        await f.FeedPkiAsync(Alice, Bob, 3, at: 150);                              // a web app's PKI packet: the key pair
        await FeedAsync(f, WebTopic.Text, Bob, Alice, id: 2, at: 200);             // a Direct message: the key pair

        foreach (var member in new[] { Alice, Bob })
        {
            var page = await PageAsync(f, member, Alice, Bob);
            Assert.Equal([200L, 150L, 100L], page.Packets.Select(p => p.RelayTimeMs));
            Assert.Equal(["web/", "msh/", "msh/"], page.Packets.Select(p => p.Topic[..4]));
        }
        var carol = await f.Service.PageAsync(Carol.Caller, new HistoryPageRequest([new PageConversation(dm.ToString())], 0, null, 500));
        Assert.Equal(403, carol.Failure!.Status);
    }
}
