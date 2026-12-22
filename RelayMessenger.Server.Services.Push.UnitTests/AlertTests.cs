using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Push.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.UnitTests;

/// <summary>Which packets alert whom: the ingest handler on the real services, History and trust through Moq.</summary>
public sealed class AlertTests : IAsyncLifetime
{
    private static readonly TestChannel Hiking = TestChannel.Hiking;
    private readonly TestBrowser _anna = new("https://fcm.googleapis.com/fcm/send/anna");
    private readonly TestBrowser _bert = new("https://fcm.googleapis.com/fcm/send/bert");
    private readonly TestBrowser _sender = new("https://fcm.googleapis.com/fcm/send/sender");
    private PushHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = await PushHost.StartAsync();
        _host.Keep(Hiking.Id);
        foreach (var browser in new[] { _anna, _bert, _sender })
        {
            _host.Trust(browser);
            Assert.True((await _host.SubscribeAsync(browser, Hiking)).IsSuccessStatusCode);
        }
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private async Task<string[]> Alerted(RelayPacket packet)
    {
        var jobs = await _host.FeedAsync(packet);
        Assert.All(jobs, job => Assert.Equal((PushKinds.Text, "Hiking"), (job.Alert.Kind, job.Alert.Channel)));
        return [.. jobs.Select(j => j.To.Endpoint).Order()];
    }

    private string[] Others => [_anna.Endpoint, _bert.Endpoint];

    [Fact]
    public async Task ASignedChannelText_AlertsEverySubscriberButTheSender()
        => Assert.Equal(Others, await Alerted(Mesh.Text(Hiking, _sender)));

    [Fact]
    public async Task AChannelPacketWithoutHeaders_NeverAlerts()
    {
        Assert.Empty(await Alerted(Mesh.Text(Hiking, _sender, headers: [])));
        foreach (var missing in new[] { AppHeaders.Kind, AppHeaders.Channel, AppHeaders.Signature })
        {
            var headers = Mesh.TextHeaders(Hiking, _sender, 2);
            headers.Remove(missing);
            Assert.Empty(await Alerted(Mesh.Text(Hiking, _sender, id: 2, headers: headers)));
        }
        var other = Mesh.TextHeaders(Hiking, _sender, 3);
        other[AppHeaders.Kind] = "reaction";
        Assert.Empty(await Alerted(Mesh.Text(Hiking, _sender, id: 3, headers: other)));
        Assert.Equal(Others, await Alerted(Mesh.Text(Hiking, _sender, id: 4)));
    }

    [Fact]
    public async Task ARadiosChannelPacket_NeverAlerts_EvenWithHeaders()
    {
        // A radio speaks MQTT 3.1.1 and cannot carry a header; a forged one still alerts nobody, because the source says "radio".
        Assert.Empty(await Alerted(Mesh.Text(Hiking, _sender, source: RelayProperties.SourceRadio)));
        Assert.Equal(Others, await Alerted(Mesh.Text(Hiking, _sender, id: 2)));
    }

    [Theory]
    [InlineData(RelayProperties.SourceWeb)]
    [InlineData(null)]
    [InlineData("something-else")]
    public async Task AnUnprovenWebPacket_NeverAlerts(string? source)
    {
        Assert.Empty(await Alerted(Mesh.Text(Hiking, _sender, source: source)));
        Assert.Empty(await _host.FeedAsync(Mesh.Dm(_sender, _anna, source: source)));
        Assert.Empty(await _host.FeedAsync(Mesh.Web(WebTopic.Text, _anna, _sender, source: source)));
        var noKey = Mesh.Text(Hiking, _sender, id: 2);
        Assert.Empty(await Alerted(Mesh.Packet(noKey.Topic, noKey.Payload.ToArray(), RelayProperties.SourceWebProven, key: null,
            headers: Mesh.TextHeaders(Hiking, _sender, 2))));
        Assert.Equal(Others, await Alerted(Mesh.Text(Hiking, _sender, id: 3)));
    }

    [Fact]
    public async Task ASignatureForAnotherSender_Packet_OrChannel_IsRefused()
    {
        // Another sender: bert signed, but the relay proved the packet came from the sender.
        var forSender = Mesh.TextHeaders(Hiking, _bert, 1);
        Assert.Empty(await Alerted(Mesh.Text(Hiking, _sender, id: 1, headers: forSender)));
        // Another packet: the signature is for id 9.
        var forPacket = Mesh.TextHeaders(Hiking, _sender, 9);
        Assert.Empty(await Alerted(Mesh.Text(Hiking, _sender, id: 2, headers: forPacket)));
        // Another channel: signed with the key of a channel of the same name but another key.
        var forChannel = Mesh.TextHeaders(TestChannel.Other with { Name = "Hiking" }, _sender, 3);
        forChannel[AppHeaders.Channel] = Hiking.Signing!.KeyId;
        Assert.Empty(await Alerted(Mesh.Text(Hiking, _sender, id: 3, headers: forChannel)));
        Assert.Equal(Others, await Alerted(Mesh.Text(Hiking, _sender, id: 4)));
    }

    [Fact]
    public async Task AnInvalidChannelKey_IsRefused()
    {
        foreach (var bad in new[] { ChannelKeyId.Keyless, new string('f', 64), new string('a', 63), "", "not hex" })
        {
            var headers = Mesh.TextHeaders(Hiking, _sender, 1);
            headers[AppHeaders.Channel] = bad;
            Assert.Empty(await Alerted(Mesh.Text(Hiking, _sender, headers: headers)));
        }
        var shortSignature = Mesh.TextHeaders(Hiking, _sender, 1);
        shortSignature[AppHeaders.Signature] = Convert.ToBase64String(new byte[10]);
        Assert.Empty(await Alerted(Mesh.Text(Hiking, _sender, headers: shortSignature)));
        Assert.Equal(Others, await Alerted(Mesh.Text(Hiking, _sender)));
    }

    [Fact]
    public async Task AnUnkeptChannel_NeverAlerts()
    {
        _host.Unkeep(Hiking.IdText);
        Assert.Empty(await Alerted(Mesh.Text(Hiking, _sender)));
        _host.Keep(Hiking.Id);
        Assert.Equal(Others, await Alerted(Mesh.Text(Hiking, _sender)));
        // The same name under another key is another conversation, and nobody kept it.
        Assert.Empty(await _host.FeedAsync(Mesh.Text(TestChannel.Other with { Name = "Hiking" }, _sender, id: 2)));
    }

    [Fact]
    public async Task APublicKeyChannel_NeedsAnApprovedSender()
    {
        var medium = TestChannel.MediumFast; // the default key, known to everyone
        var stranger = new TestBrowser("https://fcm.googleapis.com/fcm/send/stranger");
        _host.Keep(medium.Id);
        foreach (var who in new[] { _anna, stranger }) Assert.True((await _host.SubscribeAsync(who, medium)).IsSuccessStatusCode);

        // A sender nobody approved never alerts.
        Assert.Empty(await _host.FeedAsync(Mesh.Text(medium, stranger, id: 40)));
        // An approved sender alerts the approved subscribers only; the stranger's registration is stored, not approved.
        var jobs = await _host.FeedAsync(Mesh.Text(medium, _sender, id: 41));
        Assert.Equal([_anna.Endpoint], jobs.Select(j => j.To.Endpoint));

        _host.Trust(stranger);
        Assert.Equal(2, (await _host.FeedAsync(Mesh.Text(medium, _sender, id: 42))).Count);
    }

    [Fact]
    public async Task TheSamePacketAgain_AlertsOnce()
    {
        Assert.Equal(Others, await Alerted(Mesh.Text(Hiking, _sender, id: 7)));
        Assert.Empty(await Alerted(Mesh.Text(Hiking, _sender, id: 7, topic: "msh/US/2/e/Hiking/!0000bbbb"))); // another gateway's copy
        Assert.Equal(Others, await Alerted(Mesh.Text(Hiking, _sender, id: 8)));
        _host.Clock.Now += SeenPackets.Window;
        Assert.Equal(Others, await Alerted(Mesh.Text(Hiking, _sender, id: 7)));
    }

    [Fact]
    public async Task APacketWithoutAnId_NeverAlerts() => Assert.Empty(await Alerted(Mesh.Text(Hiking, _sender, id: 0)));

    [Fact]
    public async Task AChannelTextForOneNode_NeverAlerts() => Assert.Empty(await Alerted(Mesh.Text(Hiking, _sender, to: _bert.Node)));

    [Fact]
    public async Task AnyOtherTopic_IsDropped()
    {
        foreach (var topic in new[] { "msh/US/2/e/hiking/!0000aaaa", "msh/US/2/e/HikingX/!0000aaaa", "msh/EU_868/2/e/Hiking/!0000aaaa",
                     "msh/US/2/json/Hiking/!0000aaaa", "msh/US/2/e/Other/!0000aaaa", "relay/resp", "msh/US/2/e/", "msh/US/2/e/PKI/!0000aaaa" })
            Assert.Empty(await Alerted(Mesh.Text(Hiking, _sender, topic: topic)));
        Assert.Equal(Others, await Alerted(Mesh.Text(Hiking, _sender, topic: "msh/US/2/e/Hiking")));
    }

    [Fact]
    public async Task Junk_IsIgnored()
    {
        var headers = Mesh.TextHeaders(Hiking, _sender, 1);
        Assert.Empty(await Alerted(Mesh.Packet(Mesh.Topic("Hiking"), [0xFF, 0xFF, 0xFF], key: _sender.Key, headers: headers)));
        Assert.Empty(await Alerted(Mesh.Packet(Mesh.Topic("Hiking"), [], key: _sender.Key, headers: headers)));
    }

    [Fact]
    public async Task ASubscriberWhoseNodeIsBoundToAnotherKey_GetsNothing()
    {
        _host.Bound[_anna.Node] = new TestBrowser().Key;
        Assert.Equal([_bert.Endpoint], await Alerted(Mesh.Text(Hiking, _sender)));
    }

    [Fact]
    public async Task WhileHistoryIsOff_NothingAlerts()
    {
        _host.HistoryEnabled = false;
        Assert.Empty(await Alerted(Mesh.Text(Hiking, _sender)));
    }

    [Fact]
    public void SeenPackets_ForgetsTheOldestFirst()
    {
        var seen = new SeenPackets(new TestClock());
        for (uint i = 1; i <= SeenPackets.Capacity + 1; i++) seen.Add(1, i);
        Assert.False(seen.Contains(1, 1));
        Assert.True(seen.Contains(1, 2));
        Assert.True(seen.Contains(1, SeenPackets.Capacity + 1));
    }

    // ---- PKI direct messages ----

    private async Task<PushHost> DmHostAsync(params TestBrowser[] recipients)
    {
        var host = await PushHost.StartAsync();
        foreach (var r in recipients) Assert.True((await host.SubscribeAsync(r, [], allDirects: true)).IsSuccessStatusCode);
        return host;
    }

    private static string From(TestBrowser who) => "!" + who.Node.ToString("x8");

    [Fact]
    public async Task Dm_AlertsOnlyTheRecipient()
    {
        await using var host = await DmHostAsync(_anna, _bert);
        host.Keep(KeyedConversationId.Direct(_sender.PublicKey, _anna.PublicKey));
        host.Keep(KeyedConversationId.Direct(_anna.PublicKey, _bert.PublicKey));

        var job = Assert.Single(await host.FeedAsync(Mesh.Dm(_sender, _anna)));
        Assert.Equal(_anna.Endpoint, job.To.Endpoint);
        Assert.Equal(new PushAlert(1, PushKinds.Direct, From: From(_sender)), job.Alert);
        Assert.Equal(_bert.Endpoint, Assert.Single(await host.FeedAsync(Mesh.Dm(_anna, _bert, id: 2))).To.Endpoint);
        Assert.Empty(await host.FeedAsync(Mesh.Dm(_sender, _bert, id: 3))); // not kept
    }

    [Fact]
    public async Task APkiText_AlertsTheKeyInAppTo_AndNoOtherKeyWithThatNodeNumber()
    {
        var one = TestBrowser.SameNodeOne("https://fcm.googleapis.com/fcm/send/one");
        var two = TestBrowser.SameNodeTwo("https://fcm.googleapis.com/fcm/send/two");
        Assert.Equal(one.Node, two.Node);
        await using var host = await DmHostAsync(one, two);
        host.Keep(KeyedConversationId.Direct(_sender.PublicKey, one.PublicKey));
        host.Keep(KeyedConversationId.Direct(_sender.PublicKey, two.PublicKey));

        Assert.Equal(one.Endpoint, Assert.Single(await host.FeedAsync(Mesh.Dm(_sender, one))).To.Endpoint);
        Assert.Equal(two.Endpoint, Assert.Single(await host.FeedAsync(Mesh.Dm(_sender, two, id: 2))).To.Endpoint);
    }

    [Fact]
    public async Task APkiPacketWithoutKindText_NeverAlerts()
    {
        await using var host = await DmHostAsync(_anna);
        host.Keep(KeyedConversationId.Direct(_sender.PublicKey, _anna.PublicKey));
        Assert.Empty(await host.FeedAsync(Mesh.Dm(_sender, _anna, kindText: false)));       // a reaction or an acknowledgment carries app-to only
        Assert.Empty(await host.FeedAsync(Mesh.Dm(_sender, _anna, id: 2, addressed: false))); // no app-to
        Assert.Single(await host.FeedAsync(Mesh.Dm(_sender, _anna, id: 3)));
    }

    [Fact]
    public async Task APkiText_WhoseAppToIsNotThePacketsNode_NeverAlerts()
    {
        await using var host = await DmHostAsync(_anna, _bert);
        host.Keep(KeyedConversationId.Direct(_sender.PublicKey, _anna.PublicKey));
        host.Keep(KeyedConversationId.Direct(_sender.PublicKey, _bert.PublicKey));
        Assert.Empty(await host.FeedAsync(Mesh.Dm(_sender, _anna, packetTo: _bert.Node)));
        Assert.Single(await host.FeedAsync(Mesh.Dm(_sender, _anna, id: 2)));
    }

    [Fact]
    public async Task ARadiosPkiPacket_NeverAlerts()
    {
        await using var host = await DmHostAsync(_anna);
        host.Keep(KeyedConversationId.Direct(_sender.PublicKey, _anna.PublicKey));
        Assert.Empty(await host.FeedAsync(Mesh.Dm(_sender, _anna, source: RelayProperties.SourceRadio)));
        Assert.Empty(await host.FeedAsync(Mesh.Packet(Mesh.Topic("PKI"), Mesh.Envelope("PKI", 0, _sender.Node, _anna.Node, 2), RelayProperties.SourceRadio)));
        Assert.Single(await host.FeedAsync(Mesh.Dm(_sender, _anna, id: 3)));
    }

    [Fact]
    public async Task AMutedSendersKey_NeverAlerts()
    {
        await using var host = await DmHostAsync(_bert);
        Assert.True((await host.SubscribeAsync(_anna, [], allDirects: true, muted: [_sender.Hex])).IsSuccessStatusCode);
        host.Keep(KeyedConversationId.Direct(_sender.PublicKey, _anna.PublicKey));
        host.Keep(KeyedConversationId.Direct(_bert.PublicKey, _anna.PublicKey));
        Assert.Empty(await host.FeedAsync(Mesh.Dm(_sender, _anna)));
        Assert.Single(await host.FeedAsync(Mesh.Dm(_bert, _anna, id: 2)));
    }

    [Fact]
    public async Task Dm_ForADeviceWithoutAllDirects_DoesNotAlert()
    {
        await using var host = await DmHostAsync(_anna);
        Assert.True((await host.SubscribeAsync(_bert, Hiking)).IsSuccessStatusCode);
        host.Keep(KeyedConversationId.Direct(_sender.PublicKey, _bert.PublicKey));
        Assert.Empty(await host.FeedAsync(Mesh.Dm(_sender, _bert)));
    }

    [Fact]
    public async Task ADmRepeatedByAnotherGateway_AlertsOnce()
    {
        await using var host = await DmHostAsync(_anna);
        host.Keep(KeyedConversationId.Direct(_sender.PublicKey, _anna.PublicKey));
        Assert.Single(await host.FeedAsync(Mesh.Dm(_sender, _anna, id: 5)));
        Assert.Empty(await host.FeedAsync(Mesh.Dm(_sender, _anna, id: 5)));
        Assert.Single(await host.FeedAsync(Mesh.Dm(_sender, _anna, id: 6)));
    }

    [Fact]
    public async Task ADmWithTwoKeysOfOneNode_NamesNoConversationAndDropsSilently()
    {
        var one = TestBrowser.SameNodeOne("https://fcm.googleapis.com/fcm/send/one");
        var two = TestBrowser.SameNodeTwo("https://fcm.googleapis.com/fcm/send/two");
        await using var host = await DmHostAsync(two);
        Assert.Empty(await host.FeedAsync(Mesh.Dm(one, two)));
    }

    [Fact]
    public async Task ASubscriberWhoseNodeIsBoundToAnotherKey_GetsNoDmAlert()
    {
        await using var host = await DmHostAsync(_anna);
        host.Keep(KeyedConversationId.Direct(_sender.PublicKey, _anna.PublicKey));
        host.Bound[_anna.Node] = new TestBrowser().Key;
        Assert.Empty(await host.FeedAsync(Mesh.Dm(_sender, _anna)));
    }

    [Fact]
    public async Task ADmWhileHistoryIsOff_DoesNotAlert()
    {
        await using var host = await DmHostAsync(_anna);
        host.Keep(KeyedConversationId.Direct(_sender.PublicKey, _anna.PublicKey));
        host.HistoryEnabled = false;
        Assert.Empty(await host.FeedAsync(Mesh.Dm(_sender, _anna)));
    }
}
