using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using MQTTnet.Server;
using RelayMessenger.Shared;
using Xunit;
using RelayMessenger.Server.Access;
using RelayMessenger.Server.Broker;
using RelayMessenger.Server.History;
using RelayMessenger.Server.Settings;

namespace RelayMessenger.Server.UnitTests;

/// <summary>A message a test client received: mesh packet or relay answer, with the user properties the relay sets.</summary>
internal sealed record Received(string Topic, byte[] Payload, string? RelayTime, string? Replay, string? Hole = null, MqttQualityOfServiceLevel? Qos = null)
{
    public RelayResponse? Response => Topic == RelayProtocol.ResponseTopic ? RelayJson.Deserialize<RelayResponse>(Payload) : null;
    public uint From { get { MeshEnvelope.TryRead(Topic, Payload, out _, out var from, out _); return from; } }
}

/// <summary>A test client (web or radio) that records everything the relay sends it, in order.</summary>
internal sealed class Probe
{
    public IMqttClient Client = null!;
    public TestIdentity? Identity;
    public MqttClientConnectResult Ack = null!;
    public readonly List<Received> Log = new();
    private int _nextId;

    public Received[] Snapshot() { lock (Log) return Log.ToArray(); }
    public Received[] Mesh() => Snapshot().Where(r => r.Topic.StartsWith("msh/", StringComparison.Ordinal)).ToArray();
    public Received[] Responses() => Snapshot().Where(r => r.Topic == RelayProtocol.ResponseTopic).ToArray();

    /// <summary>The stream markers received, in order.</summary>
    public StreamMarker[] Markers() => Responses().Select(r => r.Response!).Where(r => r.Marker is not null).Select(r => r.Marker!).ToArray();

    /// <summary>
    /// When false, QoS 1 messages are not acknowledged on receipt (the client's <c>AutoAcknowledge</c> off, as the web client
    /// does for history): they wait in <see cref="Unacked"/> until <see cref="AckAsync"/>.
    /// </summary>
    public volatile bool AutoAck = true;
    private readonly List<MqttApplicationMessageReceivedEventArgs> _unacked = new();
    private int _maxUnacked;

    /// <summary>Messages received but not acknowledged yet.</summary>
    public int Unacked { get { lock (_unacked) return _unacked.Count; } }

    /// <summary>The most messages that were ever waiting for an acknowledgment at once.</summary>
    public int MaxUnacked => Volatile.Read(ref _maxUnacked);

    /// <summary>Acknowledges up to <paramref name="count"/> waiting messages, oldest first. Returns how many.</summary>
    public async Task<int> AckAsync(int count = int.MaxValue)
    {
        MqttApplicationMessageReceivedEventArgs[] batch;
        lock (_unacked)
        {
            batch = _unacked.Take(count).ToArray();
            _unacked.RemoveRange(0, batch.Length);
        }
        foreach (var e in batch) await e.AcknowledgeAsync(CancellationToken.None);
        return batch.Length;
    }

    public void Record(MqttApplicationMessageReceivedEventArgs e)
    {
        string? P(string n) => e.ApplicationMessage.UserProperties?.FirstOrDefault(p => p.Name == n)?.ReadValueAsString();
        if (!AutoAck && e.ApplicationMessage.QualityOfServiceLevel > MqttQualityOfServiceLevel.AtMostOnce)
        {
            e.AutoAcknowledge = false;
            lock (_unacked)
            {
                _unacked.Add(e);
                if (_unacked.Count > _maxUnacked) Volatile.Write(ref _maxUnacked, _unacked.Count);
            }
        }
        lock (Log) Log.Add(new Received(e.ApplicationMessage.Topic, System.Buffers.BuffersExtensions.ToArray(e.ApplicationMessage.Payload),
            P(RelayProtocol.RelayTimeProperty), P(RelayProtocol.ReplayFlagProperty), P(RelayProtocol.HoleProperty), e.ApplicationMessage.QualityOfServiceLevel));
    }

    public Task SubscribeAsync(string filter = "msh/#") => Client.SubscribeAsync(filter);

    public async Task SendAsync(RelayRequest request)
        => await Client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(RelayProtocol.RequestTopic).WithPayload(RelayJson.Serialize(request)).Build());

    /// <summary>Sends a request and returns the answer with the same id. Anything received before it is in <see cref="Log"/>.</summary>
    public async Task<RelayResponse> AskAsync(RelayRequest request)
    {
        var withId = request with { Id = request.Id ?? "r" + Interlocked.Increment(ref _nextId) };
        await SendAsync(withId);
        return await WaitForAsync(r => r.Id == withId.Id && r.Op == withId.Op);
    }

    public async Task<RelayResponse> WaitForAsync(Func<RelayResponse, bool> match)
    {
        for (var i = 0; i < 250; i++)
        {
            var hit = Responses().Select(r => r.Response!).FirstOrDefault(match);
            if (hit is not null) return hit;
            await Task.Delay(20);
        }
        throw new TimeoutException("No matching relay answer arrived.");
    }

    public async Task WaitForMeshAsync(int count)
    {
        for (var i = 0; i < 500 && Mesh().Length < count; i++) await Task.Delay(20);
        Assert.True(Mesh().Length >= count, $"expected {count} mesh messages, got {Mesh().Length}");
    }
}

/// <summary>A real broker on a loopback port with the relay wired like Program.cs, plus its store and a manual clock.</summary>
internal sealed class TestRelay : IAsyncDisposable
{
    public const string Region = "msh/US/2/e/";
    public static readonly ConversationId Fast = ConversationId.Channel("LongFast", 8);
    public static string TopicOf(string channel = "LongFast") => $"{Region}{channel}/!gate";

    public MqttServer Server = null!;
    public int Port;
    public ConversationStore Store = null!;
    public RelayStateStore State = null!;
    public RelayRequestHandler Handler = null!;
    public ManualTime Clock = new(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
    public string Dir = Path.Combine(Path.GetTempPath(), "relay-e2e-" + Guid.NewGuid().ToString("N"));
    public string StatePath => Path.Combine(Dir, "leases.json");

    public sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan t) => _now += t;
    }

    public static async Task<TestRelay> StartAsync(bool asDevicePort = false, RelayAdminOptions? admin = null,
        bool keepFast = true, RateLimitOptions? limits = null, HistoryOptions? history = null)
    {
        var relay = new TestRelay();
        Directory.CreateDirectory(relay.Dir);
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        relay.Port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();

        var state = new RelayStateStore(relay.StatePath, NullLogger<RelayStateStore>.Instance, relay.Clock);
        relay.State = state;
        if (keepFast) state.AddKept(Fast, "!admin");
        relay.Store = new ConversationStore(Options.Create(history ?? new HistoryOptions()), state, relay.Clock);
        relay.Handler = new RelayRequestHandler(relay.Store, NullLogger<RelayRequestHandler>.Instance);
        relay.Server = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(relay.Port)
            .WithMaxPendingMessagesPerClient(2_000).Build());
        // Same order as Program.cs: guards first, then the history wiring. The publish limit is off unless a test asks.
        RelayGuards.Attach(relay.Server, new PublishRateLimiter(Options.Create(limits ?? new RateLimitOptions { Enabled = false })), TestRelayClients.DeviceAuth,
            admin ?? new RelayAdminOptions(), state, asDevicePort ? relay.Port : -1, NullLogger.Instance);
        HistoryWiring.Attach(relay.Server, relay.Store, relay.Handler, NullLogger.Instance);
        await relay.Server.StartAsync();
        return relay;
    }

    public async Task<Probe> WebAsync(TestIdentity? identity = null, Action<IMqttClient>? beforeConnect = null)
    {
        var probe = new Probe { Identity = identity ?? TestIdentity.Create() };
        var (client, ack) = await TestRelayClients.ConnectWebAsync(Port, probe.Identity, beforeConnect: c =>
        {
            c.ApplicationMessageReceivedAsync += e => { probe.Record(e); return Task.CompletedTask; };
            beforeConnect?.Invoke(c);
        });
        probe.Client = client;
        probe.Ack = ack;
        return probe;
    }

    public async Task<Probe> RadioAsync()
    {
        var probe = new Probe();
        var (client, _) = await TestRelayClients.ConnectRadioAsync(Port, beforeConnect: c => c.ApplicationMessageReceivedAsync += e => { probe.Record(e); return Task.CompletedTask; });
        probe.Client = client;
        return probe;
    }

    /// <summary>Publishes a packet the way a client does, one minute after the previous one (distinct stored times).</summary>
    public async Task PublishAsync(Probe from, uint node, uint id, string channel = "LongFast", byte hash = 8)
    {
        Clock.Advance(TimeSpan.FromMinutes(1));
        await from.Client.PublishBinaryAsync(TopicOf(channel), HistoryEnvelope.Build(node, id, channel, hash), MqttQualityOfServiceLevel.AtLeastOnce); // acked after the relay handled it
    }

    private uint _sentinel = 0xEEEE; // a new packet each time: a web client's exact repeat is not passed on

    /// <summary>
    /// Proves that nothing else is on its way to <paramref name="probes"/>: a live packet on an unstored channel goes to
    /// all of them, and a session's messages arrive in order, so anything the relay sent earlier would show up before it.
    /// </summary>
    public async Task SentinelAsync(Probe sender, params Probe[] probes)
    {
        await sender.Client.PublishBinaryAsync(TopicOf("Sentinel"), HistoryEnvelope.Build(0xEEEE, Interlocked.Increment(ref _sentinel), "Sentinel", 1), MqttQualityOfServiceLevel.AtLeastOnce);
        foreach (var p in probes)
        {
            for (var i = 0; i < 250 && !p.Mesh().Any(m => m.Topic == TopicOf("Sentinel")); i++) await Task.Delay(20);
            Assert.Contains(p.Mesh(), m => m.Topic == TopicOf("Sentinel"));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Server.StopAsync();
        try { Directory.Delete(Dir, true); } catch (IOException) { }
    }
}

/// <summary>
/// Real broker, real MQTT clients: history leaves the relay only in answer to a web client's stream, into that session only.
/// The <c>RadioSafety_*</c> tests guard the fundamental rule: old packets must never reach a radio.
/// </summary>
public class ReplayEndToEndTests
{
    private static ConversationId Hiking => ConversationId.Channel("Hiking", 61);

    // ---- Radio safety ----

    [Theory]
    [InlineData(false)] // a radio forwarded by the phone app, on the web endpoint
    [InlineData(true)]  // a radio on the raw TCP port
    public async Task RadioSafety_DeviceCannotSendRelayRequests(bool asDevicePort)
    {
        await using var relay = await TestRelay.StartAsync(asDevicePort);
        // On the radio port only radios can connect, so the other clients are radios there.
        Func<Task<Probe>> other = asDevicePort ? relay.RadioAsync : () => relay.WebAsync();
        var web = await other();
        await relay.PublishAsync(web, 1, 1); // stored
        var radio = await relay.RadioAsync();
        var watcher = await other();
        await radio.SubscribeAsync(); await watcher.SubscribeAsync();

        await radio.SendAsync(new RelayRequest { Op = RelayOps.LeaseList, Id = "x" });
        await radio.SendAsync(new RelayRequest { Op = RelayOps.AdminList, Id = "y" });
        await relay.SentinelAsync(web, radio, watcher);

        Assert.All(radio.Snapshot(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic)); // no answer, no history
        Assert.All(watcher.Snapshot(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic)); // and nothing forwarded
    }

    /// <summary>
    /// The web client confirms nothing it did not hear: when our acknowledgment is lost with the link, it sends the same
    /// packet again on its next connection, however late. A radio must not get that second, old copy.
    /// </summary>
    [Fact]
    public async Task RadioSafety_APacketSentAgainAfterALostAcknowledgment_IsAcknowledgedButNotPassedOnAgain()
    {
        await using var relay = await TestRelay.StartAsync();
        var radio = await relay.RadioAsync();
        await radio.Client.SubscribeAsync("msh/#", MqttQualityOfServiceLevel.AtLeastOnce); // as the firmware does
        var me = TestIdentity.Create();
        var packet = HistoryEnvelope.Build(7, 1, "LongFast", 8);
        var first = await relay.WebAsync(me);
        await first.Client.PublishBinaryAsync(TestRelay.TopicOf(), packet, MqttQualityOfServiceLevel.AtLeastOnce);
        await first.Client.DisconnectAsync();
        relay.Clock.Advance(TimeSpan.FromHours(2));

        var again = await relay.WebAsync(me);
        var ack = await again.Client.PublishBinaryAsync(TestRelay.TopicOf(), packet, MqttQualityOfServiceLevel.AtLeastOnce);
        await relay.SentinelAsync(again, radio);

        Assert.True(ack.IsSuccess); // so the client stops sending it
        Assert.Single(radio.Mesh(), m => m.Topic == TestRelay.TopicOf());
        Assert.Equal(1, relay.Store.Overview().TotalPackets);
    }

    [Fact]
    public async Task RadioSafety_AConfirmedWebPacket_ReachesTheRadioAsQoS0_SoNothingWaitsForTheRadio()
    {
        await using var relay = await TestRelay.StartAsync();
        var radio = await relay.RadioAsync();
        await radio.Client.SubscribeAsync("msh/#", MqttQualityOfServiceLevel.AtLeastOnce);
        var web = await relay.WebAsync();

        await relay.PublishAsync(web, 7, 1); // QoS 1
        await radio.WaitForMeshAsync(1);

        Assert.Equal(MqttQualityOfServiceLevel.AtMostOnce, Assert.Single(radio.Mesh()).Qos);
    }

    [Fact]
    public async Task ARadiosRepeatedPacket_IsStillPassedOn()
    {
        await using var relay = await TestRelay.StartAsync();
        var radio = await relay.RadioAsync();
        var web = await relay.WebAsync();
        await web.SubscribeAsync();

        await relay.PublishAsync(radio, 7, 1);
        await relay.PublishAsync(radio, 7, 1);

        await web.WaitForMeshAsync(2);
    }

    [Fact]
    public async Task RadioSafety_DeviceNeverReceivesStreamedHistory()
    {
        await using var relay = await TestRelay.StartAsync();
        var publisher = await relay.WebAsync();
        for (uint i = 1; i <= 3; i++) await relay.PublishAsync(publisher, 7, i);
        var radio = await relay.RadioAsync();
        await radio.SubscribeAsync();
        var web = await relay.WebAsync();

        var fast = TestRelay.Fast.ToString();
        await web.AskAsync(new RelayRequest { Op = RelayOps.SyncSet, Sync = [new SyncConversation(fast, true)] });
        await web.SendAsync(new RelayRequest { Op = RelayOps.Stream, Stream = "s", Holes = [new HoleSpec("h", 0, null, [fast])] });
        await web.WaitForAsync(r => r.Op == RelayOps.Stream && r.Marker?.Done == true);
        await relay.SentinelAsync(publisher, radio);

        Assert.All(radio.Snapshot(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic));
        Assert.Equal(3, web.Mesh().Count(m => m.Replay == "1")); // the asking session got it
    }

    [Theory]
    [InlineData(false)] // a radio forwarded by the phone app, on the web endpoint
    [InlineData(true)]  // a radio on the raw TCP port
    public async Task RadioSafety_DeviceSetAndStreamAreDropped(bool asDevicePort)
    {
        await using var relay = await TestRelay.StartAsync(asDevicePort);
        Func<Task<Probe>> other = asDevicePort ? relay.RadioAsync : () => relay.WebAsync();
        var web = await other();
        for (uint i = 1; i <= 3; i++) await relay.PublishAsync(web, i, i); // stored
        var radio = await relay.RadioAsync();
        var watcher = await other();
        await radio.SubscribeAsync(); await watcher.SubscribeAsync();

        var fast = TestRelay.Fast.ToString();
        await radio.SendAsync(new RelayRequest { Op = RelayOps.SyncSet, Id = "a", Sync = [new SyncConversation(fast, true)] });
        await radio.SendAsync(new RelayRequest { Op = RelayOps.Stream, Stream = "s", Holes = [new HoleSpec("h", 0, null, [fast])] });
        await relay.SentinelAsync(web, radio, watcher);

        Assert.All(radio.Snapshot(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic)); // no answer, no marker, no history
        Assert.All(watcher.Snapshot(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic)); // and nothing forwarded
    }

    [Fact]
    public async Task RadioSafety_StreamNeverReachesDevices()
    {
        await using var relay = await TestRelay.StartAsync();
        var publisher = await relay.WebAsync();
        for (uint i = 1; i <= 5; i++) await relay.PublishAsync(publisher, 7, i);
        var radio = await relay.RadioAsync();
        await radio.SubscribeAsync(); // everything on msh/#, the way a gateway is
        var otherWeb = await relay.WebAsync();
        await otherWeb.SubscribeAsync();
        var asker = await relay.WebAsync();
        await asker.SubscribeAsync(); // also subscribed: history must not come back to it through the broker as well

        var fast = TestRelay.Fast.ToString();
        await asker.SendAsync(new RelayRequest { Op = RelayOps.SyncSet, Id = "set", Sync = [new SyncConversation(fast, true)] });
        await asker.SendAsync(new RelayRequest { Op = RelayOps.Stream, Stream = "s", Holes = [new HoleSpec("h", 0, null, [fast])] });
        await asker.WaitForAsync(r => r.Op == RelayOps.Stream && r.Marker?.Done == true);
        await relay.SentinelAsync(publisher, radio, otherWeb, asker);

        Assert.All(radio.Snapshot(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic)); // not a packet, not a marker
        Assert.All(otherWeb.Snapshot(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic)); // nor any other web session
        Assert.Equal(5, asker.Mesh().Count(m => m.Replay == "1")); // the asking session got each packet once, and only as a stream
        Assert.Single(asker.Mesh(), m => m.Replay is null); // the sentinel, live
    }

    [Fact]
    public async Task RadioSafety_RelayRequestsAreNeverForwarded()
    {
        await using var relay = await TestRelay.StartAsync();
        var asker = await relay.WebAsync();
        var other = await relay.WebAsync();
        var radio = await relay.RadioAsync();
        await asker.SubscribeAsync(); await other.SubscribeAsync(); await radio.SubscribeAsync();

        await asker.AskAsync(new RelayRequest { Op = RelayOps.SyncSet, Sync = [new SyncConversation(TestRelay.Fast.ToString(), true)] });
        await asker.AskAsync(new RelayRequest { Op = RelayOps.LeaseList });
        await relay.SentinelAsync(asker, asker, other, radio);

        Assert.DoesNotContain(other.Snapshot(), m => m.Topic.StartsWith("relay/", StringComparison.Ordinal));
        Assert.DoesNotContain(radio.Snapshot(), m => m.Topic.StartsWith("relay/", StringComparison.Ordinal));
        Assert.Equal(2, asker.Responses().Length); // only its own two answers, no echo of the requests
    }

    [Fact]
    public async Task RadioSafety_NothingIsSentOnConnect()
    {
        await using var relay = await TestRelay.StartAsync();
        var publisher = await relay.WebAsync();
        for (uint i = 1; i <= 3; i++) await relay.PublishAsync(publisher, 7, i);
        Assert.Equal(3, relay.Store.Overview().TotalPackets);

        var late = await relay.WebAsync();
        await late.SubscribeAsync();
        await relay.SentinelAsync(publisher, late);

        Assert.All(late.Snapshot(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic)); // stored packets stayed in the store
    }

    [Fact]
    public async Task RadioSafety_ARetainedPublish_IsNeverHandedToALaterSubscriber()
    {
        // MQTT "retain" would make the broker hand a packet to every later subscriber, e.g. a radio when it next
        // connects, which would put an old packet on the air. The relay clears the flag, so nothing is kept.
        await using var relay = await TestRelay.StartAsync();
        var pub = await relay.RadioAsync();
        await pub.Client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(TestRelay.TopicOf()).WithPayload(HistoryEnvelope.Build(9, 9)).WithRetainFlag(true).Build());

        var radio = await relay.RadioAsync();
        await radio.SubscribeAsync();
        var web = await relay.WebAsync();
        await relay.SentinelAsync(web, radio);
        Assert.All(radio.Snapshot(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic));
        Assert.Empty(await relay.Server.GetRetainedMessagesAsync());
    }

    [Theory]
    [InlineData("relay/#")]
    [InlineData("relay/resp")]
    [InlineData("relay/req")]
    [InlineData("#")]
    public async Task SubscribingOutsideMsh_IsRefused(string filter)
    {
        await using var relay = await TestRelay.StartAsync();
        var web = await relay.WebAsync();
        try { await web.Client.SubscribeAsync(filter); } catch (Exception) { /* the relay closes the connection */ }
        for (var i = 0; i < 100 && web.Client.IsConnected; i++) await Task.Delay(20);
        Assert.False(web.Client.IsConnected);
    }

    // ---- Live traffic ----

    [Fact]
    public async Task LivePublish_CarriesTheRelayTime_AndIsNotFlaggedAsReplay()
    {
        await using var relay = await TestRelay.StartAsync();
        var listener = await relay.WebAsync();
        await listener.SubscribeAsync();
        var publisher = await relay.WebAsync();
        await relay.PublishAsync(publisher, 7, 7);
        await listener.WaitForMeshAsync(1);

        var m = listener.Mesh().Single();
        Assert.Equal(RelayWire.ToUnixMs(relay.Store.NowUtc).ToString(), m.RelayTime);
        Assert.Null(m.Replay); // live, not history
    }

    [Fact]
    public async Task LiveTraffic_ReachesSubscribers_ButIsStoredOnlyForKeptChannels()
    {
        await using var relay = await TestRelay.StartAsync();
        var publisher = await relay.WebAsync();
        await relay.PublishAsync(publisher, 7, 1);
        await relay.PublishAsync(publisher, 7, 2, "Other", 9);
        Assert.Equal(1, relay.Store.Overview().TotalPackets);
        Assert.Equal(TestRelay.Fast.ToString(), relay.Store.Overview().Usage.Single().Conversation);
    }

    [Fact]
    public async Task BadRequests_AreAnsweredWithAnError()
    {
        await using var relay = await TestRelay.StartAsync();
        var web = await relay.WebAsync();
        await web.Client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(RelayProtocol.RequestTopic).WithPayload("not json"u8.ToArray()).Build());
        await web.Client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(RelayProtocol.RequestTopic).WithPayload(new byte[RelayProtocol.MaxRequestBytes + 1]).Build());
        Assert.Equal(RelayErrors.BadRequest, (await web.AskAsync(new RelayRequest { Op = RelayOps.SyncSet })).Error);
        Assert.Equal(RelayErrors.Unknown, (await web.AskAsync(new RelayRequest { Op = "history.explode" })).Error);
        for (var i = 0; i < 100 && web.Responses().Length < 4; i++) await Task.Delay(20);
        Assert.Equal(4, web.Responses().Length);
        Assert.Equal(RelayErrors.BadRequest, web.Responses()[0].Response!.Error);
        Assert.Equal(RelayErrors.BadRequest, web.Responses()[1].Response!.Error);
    }

    // ---- Status pushes ----

    [Fact]
    public async Task Set_PushesStatus_WhenAnAdminKeepsOrUnkeeps_OnlyForConversationsInTheSet()
    {
        var admin = TestIdentity.Create();
        await using var relay = await TestRelay.StartAsync(admin: new RelayAdminOptions { AdminKeys = [admin.PublicKeyBase64] });
        var adminProbe = await relay.WebAsync(admin);
        var inSet = await relay.WebAsync();
        var outside = await relay.WebAsync();
        var hiking = Hiking.ToString();

        var first = await inSet.AskAsync(new RelayRequest { Op = RelayOps.SyncSet, Sync = [new SyncConversation(hiking, false)] });
        Assert.False(first.Statuses!.Single().Stored);
        await outside.AskAsync(new RelayRequest { Op = RelayOps.SyncSet, Sync = [] });

        await adminProbe.AskAsync(new RelayRequest { Op = RelayOps.AdminKeep, Conversation = hiking });
        var kept = await inSet.WaitForAsync(r => r.Op == RelayOps.Status && r.Status!.Stored);
        Assert.Null(kept.Id);
        Assert.True(kept.Status!.Kept);

        await adminProbe.AskAsync(new RelayRequest { Op = RelayOps.AdminUnkeep, Conversation = hiking });
        await inSet.WaitForAsync(r => r.Op == RelayOps.Status && !r.Status!.Stored);

        // A session that did not name the conversation hears nothing about it.
        var before = outside.Responses().Length;
        await outside.AskAsync(new RelayRequest { Op = RelayOps.SyncSet, Sync = [] });
        Assert.Equal(before + 1, outside.Responses().Length); // just its own answer

        // A new set replaces the old: after leaving, no more pushes for it.
        await inSet.AskAsync(new RelayRequest { Op = RelayOps.SyncSet, Sync = [] });
        var count = inSet.Responses().Length;
        await adminProbe.AskAsync(new RelayRequest { Op = RelayOps.AdminKeep, Conversation = hiking });
        await inSet.AskAsync(new RelayRequest { Op = RelayOps.SyncSet, Sync = [] });
        Assert.Equal(count + 1, inSet.Responses().Length);
    }

    // ---- Admin ----

    [Fact]
    public async Task AdminOps_WorkForAnAdminIdentity()
    {
        var admin = TestIdentity.Create();
        await using var relay = await TestRelay.StartAsync(admin: new RelayAdminOptions { AdminKeys = [admin.PublicKeyBase64] }, keepFast: false);
        var web = await relay.WebAsync(admin);
        var hiking = Hiking.ToString();

        var keep = await web.AskAsync(new RelayRequest { Op = RelayOps.AdminKeep, Conversation = hiking });
        Assert.Null(keep.Error);
        Assert.True(keep.Status!.Kept);

        await relay.PublishAsync(web, admin.Node, 1, "Hiking", 61);
        await relay.PublishAsync(web, admin.Node, 2, "Hiking", 61);
        var list = await web.AskAsync(new RelayRequest { Op = RelayOps.AdminList });
        Assert.Equal(KeyText.Node(admin.Node), list.Admin!.Kept.Single().By);
        Assert.Equal(hiking, list.Admin.Kept.Single().Conversation);
        Assert.Equal(2, list.Admin.Usage.Single().Packets);

        var purge = await web.AskAsync(new RelayRequest { Op = RelayOps.AdminPurge, Conversation = hiking });
        Assert.Equal(2, purge.Count);
        await relay.PublishAsync(web, admin.Node, 3, "Hiking", 61);
        Assert.Equal(1, (await web.AskAsync(new RelayRequest { Op = RelayOps.AdminPurge })).Count); // everything
        Assert.Equal(0, relay.Store.Overview().TotalPackets);

        Assert.Equal(RelayErrors.BadRequest, (await web.AskAsync(new RelayRequest { Op = RelayOps.AdminKeep, Conversation = "dm:00000100:00000200" })).Error);
        Assert.Equal(RelayErrors.BadRequest, (await web.AskAsync(new RelayRequest { Op = RelayOps.AdminKeep })).Error);
        Assert.Equal(RelayErrors.BadRequest, (await web.AskAsync(new RelayRequest { Op = RelayOps.AdminPurge, Conversation = "junk" })).Error);

        var unkeep = await web.AskAsync(new RelayRequest { Op = RelayOps.AdminUnkeep, Conversation = hiking });
        Assert.False(unkeep.Status!.Kept);
        Assert.Empty((await web.AskAsync(new RelayRequest { Op = RelayOps.AdminList })).Admin!.Kept);
    }

    [Fact]
    public async Task AdminOps_AreForbidden_ForAnonymousAndForSomeoneClaimingAnAdminKey()
    {
        var admin = TestIdentity.Create();
        await using var relay = await TestRelay.StartAsync(admin: new RelayAdminOptions { AdminKeys = [admin.PublicKeyBase64] });
        var anonymous = await relay.WebAsync();
        var impostor = await relay.WebAsync(TestIdentity.Create().Impersonating(admin)); // claims the key, cannot prove it
        foreach (var web in new[] { anonymous, impostor })
            foreach (var op in new[] { RelayOps.AdminList, RelayOps.AdminKeep, RelayOps.AdminUnkeep, RelayOps.AdminPurge })
                Assert.Equal(RelayErrors.Forbidden, (await web.AskAsync(new RelayRequest { Op = op, Conversation = Hiking.ToString() })).Error);
        Assert.DoesNotContain(relay.Store.Overview().Kept, k => k.Conversation == Hiking.ToString());
        Assert.Single(relay.Store.Overview().Kept); // only LongFast, as before
    }

    // ---- Trust, state file ----

    [Fact]
    public async Task Trust_AdminOwnPackets_AndRadioPackets_AreTrusted_OtherWebPacketsAreNot()
    {
        var admin = TestIdentity.Create();
        await using var relay = await TestRelay.StartAsync(admin: new RelayAdminOptions { AdminKeys = [admin.PublicKeyBase64] });
        var adminProbe = await relay.WebAsync(admin);
        var anonymous = await relay.WebAsync();
        var radio = await relay.RadioAsync();

        await relay.PublishAsync(adminProbe, admin.Node, 1);  // admin, from == its node: trusted
        await relay.PublishAsync(adminProbe, 0x999, 2);  // admin relaying someone else's packet: untrusted
        await relay.PublishAsync(anonymous, 0x700, 3);   // anonymous: untrusted
        await relay.PublishAsync(radio, 0x888, 4);       // logged-in radio: trusted

        var usage = relay.Store.Overview().Usage.Single();
        Assert.Equal(4, usage.Packets);
        Assert.Equal(2, usage.Untrusted);
    }

    [Fact]
    public async Task KeptChannels_AreWrittenToTheStateFile_AndReloadedByANewStore()
    {
        var admin = TestIdentity.Create();
        await using var relay = await TestRelay.StartAsync(admin: new RelayAdminOptions { AdminKeys = [admin.PublicKeyBase64] }, keepFast: false);
        var web = await relay.WebAsync(admin);
        await web.AskAsync(new RelayRequest { Op = RelayOps.AdminKeep, Conversation = Hiking.ToString() });
        Assert.True(File.Exists(relay.StatePath));

        var reloaded = new RelayStateStore(relay.StatePath, NullLogger<RelayStateStore>.Instance);
        Assert.True(reloaded.IsKept(Hiking));
        var store = new ConversationStore(Options.Create(new HistoryOptions()), reloaded);
        Assert.True(store.Add(TestRelay.TopicOf("Hiking"), HistoryEnvelope.Build(1, 1, "Hiking", 61), true)); // stored again after a restart
    }

    [Fact]
    public async Task ConnackCarriesTheServerClock_ForEveryAcceptedSession()
    {
        await using var relay = await TestRelay.StartAsync();
        var (web, webAck) = await TestRelayClients.ConnectWebAsync(relay.Port);
        var (radio, radioAck) = await TestRelayClients.ConnectRadioAsync(relay.Port, version: MqttProtocolVersion.V500);
        Assert.Equal(RelayWire.ToUnixMs(relay.Store.NowUtc).ToString(), TestRelayClients.Property(webAck, RelayProtocol.ServerTimeProperty));
        Assert.NotNull(TestRelayClients.Property(radioAck, RelayProtocol.ServerTimeProperty));
        await web.DisconnectAsync(); await radio.DisconnectAsync();
    }

    [Fact]
    public async Task ConnackCarriesTheRelayEpoch_TheTimeTheRelayStarted()
    {
        await using var relay = await TestRelay.StartAsync();
        var started = RelayWire.ToUnixMs(relay.Store.NowUtc);
        relay.Clock.Advance(TimeSpan.FromHours(3));
        var (web, webAck) = await TestRelayClients.ConnectWebAsync(relay.Port);
        var (radio, radioAck) = await TestRelayClients.ConnectRadioAsync(relay.Port, version: MqttProtocolVersion.V500);
        foreach (var ack in new[] { webAck, radioAck })
        {
            Assert.Equal(started.ToString(), TestRelayClients.Property(ack, RelayProtocol.RelayEpochProperty)); // when it started, not now
            Assert.Equal(RelayWire.ToUnixMs(relay.Store.NowUtc).ToString(), TestRelayClients.Property(ack, RelayProtocol.ServerTimeProperty));
        }
        await web.DisconnectAsync(); await radio.DisconnectAsync();
    }
}
