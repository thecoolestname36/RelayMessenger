using System.Security.Cryptography;
using Google.Protobuf;
using Meshtastic.Protobufs;
using Moq;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Server.Services.Push.Services;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.UnitTests;

/// <summary>Which packets alert whom: the ingest handler on the real services, History and trust through Moq.</summary>
public sealed class AlertTests : IAsyncLifetime
{
    private static readonly TestChannel Hiking = TestChannel.Hiking;
    private readonly TestBrowser _anna = new("https://fcm.googleapis.com/fcm/send/anna");
    private readonly TestBrowser _bert = new("https://fcm.googleapis.com/fcm/send/bert");
    private readonly TestBrowser _owner = new("https://fcm.googleapis.com/fcm/send/owner");
    private PushHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = await PushHost.StartAsync();
        await _host.EnableAsync(_owner, Hiking);
        foreach (var browser in new[] { _anna, _bert })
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

    private string[] Both => [_anna.Endpoint, _bert.Endpoint];

    [Fact]
    public async Task Text_AlertsEverySubscriberOfTheChannel() => Assert.Equal(Both, await Alerted(Mesh.Text(Hiking)));

    [Fact]
    public async Task Text_DoesNotAlertItsOwnSender() => Assert.Equal([_bert.Endpoint], await Alerted(Mesh.Text(Hiking, from: _anna.Node)));

    [Fact]
    public async Task AddressedText_AlertsOnlyTheAddressee_AsADirectMessageFromItsSender()
    {
        // The app shows it in the sender's direct thread, so the tap must open that thread, not the channel.
        var job = Assert.Single(await _host.FeedAsync(Mesh.Text(Hiking, id: 1, to: _bert.Node)));
        Assert.Equal(_bert.Endpoint, job.To.Endpoint);
        Assert.Equal((PushKinds.Direct, (string?)null, "!0badcafe"), (job.Alert.Kind, job.Alert.Channel, job.Alert.From));
        Assert.Empty(await _host.FeedAsync(Mesh.Text(Hiking, id: 2, to: 0x12345678)));
    }

    [Fact]
    public async Task AddressedText_FromASenderTheAddresseeMuted_DoesNotAlert()
    {
        Assert.True((await _host.SubscribeAsync(_bert, c => [_host.Entry(c, _bert, Hiking)], muted: [Mesh.Sender])).IsSuccessStatusCode);
        Assert.Empty(await _host.FeedAsync(Mesh.Text(Hiking, id: 1, to: _bert.Node)));
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 2))); // what the sender writes to the channel still alerts
    }

    /// <summary>Push reads channel packets, so it can tell a reaction (Meshtastic's: an emoji flag on a reply) and never alerts for one.</summary>
    [Fact]
    public async Task AReaction_NeverAlerts_ToTheChannel_NorToTheOneItIsAddressedTo()
    {
        Assert.Empty(await Alerted(Mesh.Text(Hiking, id: 1, text: "👍", emoji: 1, replyId: 7)));
        Assert.Empty(await _host.FeedAsync(Mesh.Text(Hiking, id: 2, text: "👍", emoji: 1, replyId: 7, to: _bert.Node)));
    }

    /// <summary>As Meshtastic tells one: an emoji flag without a message named, or a reply, is a text like any other.</summary>
    [Fact]
    public async Task AReply_OrAnEmojiFlagOnNoMessage_AlertsLikeAnyText()
    {
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 1, replyId: 7)));
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 2, emoji: 1)));
    }

    /// <summary>Anyone who can publish to the topic can make one, without the channel's key (§0).</summary>
    [Fact]
    public async Task Push_IgnoresPlaintext()
    {
        Assert.Empty(await Alerted(Mesh.Text(Hiking, id: 3, encrypted: false)));
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 3))); // the plaintext copy did not take the encrypted one's slot
    }

    [Fact]
    public async Task Push_IgnoresPlaintextDirects()
    {
        await using var host = await DmHostAsync(_anna);
        host.Keep(KeyedConversationId.Direct(0x0CA2, _anna.Node));
        Assert.Empty(await host.FeedAsync(Mesh.Dm(0x0CA2, _anna.Node, id: 9).WithPayload(Mesh.Pki(0x0CA2, _anna.Node, 9, encrypted: false))));
        Assert.Single(await host.FeedAsync(Mesh.Dm(0x0CA2, _anna.Node, id: 9)));
    }

    [Fact]
    public async Task APacketThatDoesNotDecrypt_UnderTheRightChannelHash_IsIgnored()
    {
        var otherKey = MeshChannelKey.FromExpanded("Hiking", Enumerable.Repeat((byte)9, 16).ToArray())!;
        var envelope = ServiceEnvelope.Parser.ParseFrom(Mesh.Envelope(Hiking, key: otherKey));
        envelope.Packet.Channel = Hiking.Key.Hash;
        Assert.Empty(await Alerted(Mesh.Packet(Mesh.Topic("Hiking"), envelope.ToByteArray())));
    }

    [Fact]
    public async Task ATextWithNothingInIt_IsIgnored() => Assert.Empty(await Alerted(Mesh.Text(Hiking, text: "")));

    [Theory]
    [InlineData(PortNum.PositionApp)]
    [InlineData(PortNum.NodeinfoApp)]
    [InlineData(PortNum.TelemetryApp)]
    [InlineData(PortNum.RoutingApp)]
    public async Task OtherKinds_NeverAlert(PortNum port) => Assert.Empty(await Alerted(Mesh.Text(Hiking, port: port)));

    [Fact]
    public async Task APositionRequest_DoesNotAlert() => Assert.Empty(await Alerted(Mesh.Text(Hiking, to: _bert.Node, port: PortNum.PositionApp, wantResponse: true)));

    [Fact]
    public async Task AnyOtherTopic_IsDropped()
    {
        foreach (var topic in new[] { "msh/US/2/e/hiking/!0000aaaa", "msh/US/2/e/HikingX/!0000aaaa", "msh/EU_868/2/e/Hiking/!0000aaaa",
                     "msh/US/2/json/Hiking/!0000aaaa", "msh/US/2/e/Other/!0000aaaa", "relay/resp", "msh/US/2/e/", "msh/US/2/e/PKI/!0000aaaa" })
            Assert.Empty(await Alerted(Mesh.Text(Hiking, topic: topic)));
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, topic: "msh/US/2/e/Hiking")));
    }

    [Fact]
    public async Task ARepeatFromAnotherGateway_DoesNotAlertAgain_ForTenMinutes()
    {
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 7)));
        Assert.Empty(await Alerted(Mesh.Text(Hiking, id: 7, topic: "msh/US/2/e/Hiking/!0000bbbb")));
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 8)));
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 7, from: 0x01020304))); // same id, another sender
        _host.Clock.Now += SeenPackets.Window;
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 7)));
    }

    [Fact]
    public async Task APacketWithoutAnId_IsNeverTakenForARepeat()
    {
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 0)));
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 0)));
    }

    [Fact]
    public async Task ACopyThatCannotBeRead_DoesNotHideALaterGoodOne()
    {
        var otherKey = MeshChannelKey.FromExpanded("Hiking", Enumerable.Repeat((byte)9, 16).ToArray())!;
        Assert.Empty(await Alerted(Mesh.Text(Hiking, id: 5, key: otherKey)));
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 5)));
    }

    [Fact]
    public async Task AnEncryptedPacketWithAnotherChannelHash_IsNotDecrypted()
    {
        var envelope = ServiceEnvelope.Parser.ParseFrom(Mesh.Envelope(Hiking));
        envelope.Packet.Channel ^= 1;
        Assert.Empty(await Alerted(Mesh.Packet(Mesh.Topic("Hiking"), envelope.ToByteArray())));
    }

    [Fact]
    public async Task Junk_IsIgnored()
    {
        Assert.Empty(await Alerted(Mesh.Packet(Mesh.Topic("Hiking"), [0xFF, 0xFF, 0xFF])));
        Assert.Empty(await Alerted(Mesh.Packet(Mesh.Topic("Hiking"), [])));
    }

    [Fact]
    public async Task AChannelNobodyLeased_NeverAlerts()
    {
        var other = new TestChannel("Other", Hiking.Psk);
        Assert.Empty(await _host.FeedAsync(Mesh.Text(other)));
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

    [Fact]
    public async Task UnkeptChat_NeverAlerts()
    {
        _host.Unkeep(Hiking.IdText);
        Assert.Empty(await Alerted(Mesh.Text(Hiking)));
        var dm = KeyedConversationId.Direct(0x1111, _anna.Node);
        Assert.Empty(await _host.FeedAsync(Mesh.Dm(0x1111, _anna.Node))); // not kept, whoever subscribed
        _host.Keep(dm);
        _host.Keep(Hiking.Id);
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking)));
    }

    [Fact]
    public async Task ATrustedOnlyChannel_AlertsApprovedSubscribersOnly()
    {
        var medium = TestChannel.MediumFast; // the default key, known to everyone
        await _host.EnableAsync(_owner, medium);
        var stranger = new TestBrowser("https://fcm.googleapis.com/fcm/send/stranger");
        Assert.True((await _host.SubscribeAsync(_anna, medium)).IsSuccessStatusCode);
        Assert.True((await _host.SubscribeAsync(stranger, medium)).IsSuccessStatusCode);

        var jobs = await _host.FeedAsync(Mesh.Text(medium, id: 40));
        Assert.Equal([_anna.Endpoint], jobs.Select(j => j.To.Endpoint)); // stranger's registration is stored, but not approved

        _host.Trust(stranger);
        Assert.Equal(2, (await _host.FeedAsync(Mesh.Text(medium, id: 41))).Count);
        _host.Levels.Remove(stranger.Key);
        Assert.Single(await _host.FeedAsync(Mesh.Text(medium, id: 42)));
    }

    // ---- Direct messages ----

    private async Task<PushHost> DmHostAsync(params TestBrowser[] recipients)
    {
        var host = await PushHost.StartAsync();
        foreach (var r in recipients) Assert.True((await host.SubscribeAsync(r, c => [], allDirects: true)).IsSuccessStatusCode);
        return host;
    }

    [Fact]
    public async Task Dm_AlertsOnlyTheRecipient()
    {
        await using var host = await DmHostAsync(_anna, _bert);
        host.Keep(KeyedConversationId.Direct(0x0CA2, _anna.Node));
        host.Keep(KeyedConversationId.Direct(_anna.Node, _bert.Node));

        var jobs = await host.FeedAsync(Mesh.Dm(0x0CA2, _anna.Node));
        var job = Assert.Single(jobs);
        Assert.Equal(_anna.Endpoint, job.To.Endpoint);
        Assert.Equal(new PushAlert(1, PushKinds.Direct, From: "!00000ca2"), job.Alert);

        Assert.Equal(_bert.Endpoint, Assert.Single(await host.FeedAsync(Mesh.Dm(_anna.Node, _bert.Node, id: 2))).To.Endpoint);
        Assert.Empty(await host.FeedAsync(Mesh.Dm(0x0CA2, 0x7777, id: 3)));                      // not kept: nobody subscribed anyway
        Assert.Empty(await host.FeedAsync(Mesh.Dm(_anna.Node, 0x7777, id: 4)));                  // the sender is not alerted of their own message
    }

    [Fact]
    public async Task Dm_ForADeviceWithoutAllDirects_OrAMutedPeer_DoesNotAlert()
    {
        await using var host = await DmHostAsync(_anna);
        Assert.True((await host.SubscribeAsync(_bert, c => [Entry(host, c, _bert)], allDirects: false)).IsSuccessStatusCode);
        host.Keep(KeyedConversationId.Direct(0x0CA2, _bert.Node));
        host.Keep(KeyedConversationId.Direct(0x0CA2, _anna.Node));
        Assert.Empty(await host.FeedAsync(Mesh.Dm(0x0CA2, _bert.Node)));
        Assert.Single(await host.FeedAsync(Mesh.Dm(0x0CA2, _anna.Node, id: 2)));

        Assert.True((await host.SubscribeAsync(_anna, c => [], allDirects: true, muted: [0x0CA2])).IsSuccessStatusCode);
        Assert.Empty(await host.FeedAsync(Mesh.Dm(0x0CA2, _anna.Node, id: 3)));
        host.Keep(KeyedConversationId.Direct(0x0CB3, _anna.Node));
        Assert.Single(await host.FeedAsync(Mesh.Dm(0x0CB3, _anna.Node, id: 4)));
    }

    private static PushChannelEntry Entry(PushHost host, ChallengeResponse c, TestBrowser who) => host.Entry(c, who, Hiking);

    [Theory]
    [InlineData(RelayProperties.SourceWeb, false)]
    [InlineData(null, false)]
    [InlineData("something-else", false)]
    [InlineData(RelayProperties.SourceRadio, true)]
    [InlineData(RelayProperties.SourceWebProven, true)]
    public async Task Dm_UnprovenWebSourceNeverAlerts(string? source, bool alerts)
    {
        await using var host = await DmHostAsync(_anna);
        host.Keep(KeyedConversationId.Direct(0x0CA2, _anna.Node));
        var jobs = await host.FeedAsync(Mesh.Dm(0x0CA2, _anna.Node, source: source, key: source == RelayProperties.SourceWebProven ? _bert.Key : null));
        Assert.Equal(alerts, jobs.Count == 1);
    }

    [Fact]
    public async Task ADmRepeatedByAnotherGateway_AlertsOnce()
    {
        await using var host = await DmHostAsync(_anna);
        host.Keep(KeyedConversationId.Direct(0x0CA2, _anna.Node));
        Assert.Single(await host.FeedAsync(Mesh.Dm(0x0CA2, _anna.Node, id: 5)));
        Assert.Empty(await host.FeedAsync(Mesh.Dm(0x0CA2, _anna.Node, id: 5, source: RelayProperties.SourceWebProven)));
        Assert.Single(await host.FeedAsync(Mesh.Dm(0x0CA2, _anna.Node, id: 6)));
    }

    /// <summary>A trusted node's DMs alert only when they come from its bound key (a proven web session) or a radio.</summary>
    [Fact]
    public async Task ForgedSender_ForATrustedNode_NeverAlerts()
    {
        await using var host = await DmHostAsync(_anna);
        host.Keep(KeyedConversationId.Direct(_bert.Node, _anna.Node));
        host.Bound[_bert.Node] = _bert.Key;
        var forger = new TestBrowser();

        Assert.Empty(await host.FeedAsync(Mesh.Dm(_bert.Node, _anna.Node, id: 1, RelayProperties.SourceWebProven, forger.Key)));
        Assert.Empty(await host.FeedAsync(Mesh.Dm(_bert.Node, _anna.Node, id: 2, RelayProperties.SourceWebProven, key: null)));
        Assert.Single(await host.FeedAsync(Mesh.Dm(_bert.Node, _anna.Node, id: 3, RelayProperties.SourceWebProven, _bert.Key)));
        Assert.Single(await host.FeedAsync(Mesh.Dm(_bert.Node, _anna.Node, id: 4, RelayProperties.SourceRadio))); // RF proves nothing, so it is not refused
    }

    /// <summary>At send time, a subscriber whose node belongs to another trusted key gets nothing.</summary>
    [Fact]
    public async Task UnboundKey_GetsNoAlerts()
    {
        await using var host = await DmHostAsync(_anna);
        await host.EnableAsync(_owner, Hiking);
        Assert.True((await host.SubscribeAsync(_anna, c => [host.Entry(c, _anna, Hiking)], allDirects: true)).IsSuccessStatusCode);
        host.Keep(KeyedConversationId.Direct(0x0CA2, _anna.Node));
        host.Trust(_anna);

        Assert.Single(await host.FeedAsync(Mesh.Dm(0x0CA2, _anna.Node, id: 1)));
        Assert.Single(await host.FeedAsync(Mesh.Text(Hiking, id: 1)));
        host.Bound[_anna.Node] = new TestBrowser().Key; // the node now belongs to another key
        Assert.Empty(await host.FeedAsync(Mesh.Dm(0x0CA2, _anna.Node, id: 2)));
        Assert.Empty(await host.FeedAsync(Mesh.Text(Hiking, id: 2)));
        host.Bound[_anna.Node] = _anna.Key;
        Assert.Single(await host.FeedAsync(Mesh.Dm(0x0CA2, _anna.Node, id: 3)));
    }

    [Fact]
    public async Task HistoryDisabled_KeepsChannelKeys()
    {
        var key = await _host.Leases.GetKeyAsync(Hiking.IdText);
        Assert.NotNull(key);
        _host.HistoryEnabled = false;

        Assert.Empty(await Alerted(Mesh.Text(Hiking, id: 90)));
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, (await _host.PostLeaseAsync(_owner, Hiking)).StatusCode); // nothing is offered
        await _host.Get<IPushLeaseService>().OnUnkeptAsync(Hiking.Id);                                                         // nothing is dropped
        await _host.Get<IPushLeaseService>().PruneUnkeptAsync();
        _host.Unkeep(Hiking.IdText);
        await _host.Get<IPushLeaseService>().PruneUnkeptAsync();
        Assert.Equal(key, await _host.Leases.GetKeyAsync(Hiking.IdText));
        Assert.Single(await _host.Leases.GetByConversationAsync(Hiking.IdText));

        _host.HistoryEnabled = true;
        _host.Keep(Hiking.Id);
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 91)));
    }

    [Fact]
    public async Task Revoke_DisablesPushForTheConversation()
    {
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 1)));
        await _host.Get<IPushLeaseService>().OnRevokedAsync(_owner.Key); // Access revoked the only lease holder
        Assert.Empty(await Alerted(Mesh.Text(Hiking, id: 2)));
        Assert.Null(await _host.Leases.GetKeyAsync(Hiking.IdText));      // option A: history stays kept, notifications are off
        Assert.Empty(await _host.Leases.GetAllAsync());
        _host.Hub.Verify(h => h.StatusChangedAsync(Hiking.Id, It.IsAny<CancellationToken>()), Times.AtLeastOnce);

        // Any trusted member can enable them again by uploading the key.
        await _host.EnableAsync(_bert, Hiking);
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 3)));
    }

    [Fact]
    public async Task Revoke_ThroughTheAccessSubscriber_KeepsAChannelAnotherUserLeased()
    {
        await _host.EnableAsync(_bert, Hiking);
        var subscriber = _host.Get<IEnumerable<RelayMessenger.Server.Services.Common.Access.IAccessSubscriber>>().Single();
        await subscriber.OnRevokedAsync(_owner.Key, _owner.Node);
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 2)));
        await subscriber.OnRevokedAsync(_bert.Key, _bert.Node);
        Assert.Empty(await Alerted(Mesh.Text(Hiking, id: 3)));
    }

    [Fact]
    public async Task LeavingAChannel_KeepsOthersNotified()
    {
        // Leaving releases only the leaver's history keep: History still keeps the chat for someone else, Unkept is never raised,
        // and the leaver's push lease (which holds the key) stays.
        await _host.EnableAsync(_bert, Hiking);
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 1)));
        Assert.Equal(2, (await _host.Leases.GetByConversationAsync(Hiking.IdText)).Count);
        Assert.Equal(Both, await Alerted(Mesh.Text(Hiking, id: 2)));
        Assert.NotNull(await _host.Leases.GetKeyAsync(Hiking.IdText));

        // Only the explicit action turns it off, and for everyone.
        var response = await _host.As(_bert).DeleteAsync(ServicesRoutes.WithConversation(ServicesRoutes.PushLease, Hiking.IdText));
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await Alerted(Mesh.Text(Hiking, id: 3)));
        Assert.Empty(await _host.Leases.GetAllAsync());
    }

    [Fact]
    public async Task Unkeep_DropsChannelKeys()
    {
        Assert.NotNull(await _host.Leases.GetKeyAsync(Hiking.IdText));
        _host.Unkeep(Hiking.IdText);
        _host.KeptMock.Raise(k => k.Unkept += null, Hiking.Id); // History: the last keeper went
        await WaitAsync(async () => await _host.Leases.GetKeyAsync(Hiking.IdText) is null);
        Assert.Empty(await _host.Leases.GetAllAsync());
        Assert.Empty(await Alerted(Mesh.Text(Hiking)));

        // Even if the chat is kept again, nothing alerts until someone uploads the key.
        _host.Keep(Hiking.Id);
        Assert.Empty(await Alerted(Mesh.Text(Hiking, id: 2)));
    }

    [Fact]
    public async Task AtStartup_LeasesOfChannelsNoLongerKept_AreDropped()
    {
        var dir = Directory.CreateTempSubdirectory("push-test-").FullName;
        await using (var first = await PushHost.StartAsync(dir: dir))
        {
            await first.EnableAsync(_owner, Hiking);
            await first.EnableAsync(_owner, TestChannel.MediumFast);
        }
        // The state files survive; History no longer keeps Hiking (an event was missed).
        try
        {
            await using var second = await PushHost.StartAsync(dir: dir);
            Assert.Empty(await second.Leases.GetAllAsync()); // nothing is kept any more
            Assert.Null(await second.Leases.GetKeyAsync(Hiking.IdText));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await condition()) return;
            await Task.Delay(10);
        }
        Assert.Fail("The condition did not become true.");
    }
}

internal static class RelayPacketExtensions
{
    public static RelayPacket WithPayload(this RelayPacket packet, byte[] payload) => packet with { Payload = payload };
}
