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
internal sealed record Received(string Topic, byte[] Payload, string? RelayTime, string? Replay)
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

    public void Record(MqttApplicationMessageReceivedEventArgs e)
    {
        string? P(string n) => e.ApplicationMessage.UserProperties?.FirstOrDefault(p => p.Name == n)?.ReadValueAsString();
        lock (Log) Log.Add(new Received(e.ApplicationMessage.Topic, System.Buffers.BuffersExtensions.ToArray(e.ApplicationMessage.Payload),
            P(RelayProtocol.RelayTimeProperty), P(RelayProtocol.ReplayFlagProperty)));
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

    public static async Task<TestRelay> StartAsync(bool asDevicePort = false, RelayAdminOptions? admin = null, int maxPending = 2_000,
        Action<RelayRequestHandler>? tune = null, bool keepFast = true, RateLimitOptions? limits = null, HistoryOptions? history = null)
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
        tune?.Invoke(relay.Handler);
        relay.Server = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(relay.Port)
            .WithMaxPendingMessagesPerClient(maxPending).Build());
        // Same order as Program.cs: guards first, then the history wiring. The publish limit is off unless a test asks.
        RelayGuards.Attach(relay.Server, new PublishRateLimiter(Options.Create(limits ?? new RateLimitOptions { Enabled = false })), TestRelayClients.DeviceAuth,
            admin ?? new RelayAdminOptions(), state, asDevicePort ? relay.Port : -1, NullLogger.Instance);
        HistoryWiring.Attach(relay.Server, relay.Store, relay.Handler, NullLogger.Instance);
        await relay.Server.StartAsync();
        return relay;
    }

    public async Task<Probe> WebAsync(TestIdentity? identity = null)
    {
        var probe = new Probe { Identity = identity ?? TestIdentity.Create() };
        var (client, ack) = await TestRelayClients.ConnectWebAsync(Port, probe.Identity, beforeConnect: c => c.ApplicationMessageReceivedAsync += e => { probe.Record(e); return Task.CompletedTask; });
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

    /// <summary>
    /// Proves that nothing else is on its way to <paramref name="probes"/>: a live packet on an unstored channel goes to
    /// all of them, and a session's messages arrive in order, so anything the relay sent earlier would show up before it.
    /// </summary>
    public async Task SentinelAsync(Probe sender, params Probe[] probes)
    {
        await sender.Client.PublishBinaryAsync(TopicOf("Sentinel"), HistoryEnvelope.Build(0xEEEE, 0xEEEE, "Sentinel", 1), MqttQualityOfServiceLevel.AtLeastOnce);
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
/// Real broker, real MQTT clients: history leaves the relay only in answer to a web client's fetch, into that session only.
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

        await radio.SendAsync(new RelayRequest { Op = RelayOps.Fetch, Id = "x", Conversation = TestRelay.Fast.ToString() });
        await radio.SendAsync(new RelayRequest { Op = RelayOps.Summary, Id = "y", Conversations = [TestRelay.Fast.ToString()] });
        await relay.SentinelAsync(web, radio, watcher);

        Assert.All(radio.Snapshot(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic)); // no answer, no history
        Assert.All(watcher.Snapshot(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic)); // and nothing forwarded
    }

    [Fact]
    public async Task RadioSafety_DeviceNeverReceivesFetchedHistory()
    {
        await using var relay = await TestRelay.StartAsync();
        var publisher = await relay.WebAsync();
        for (uint i = 1; i <= 3; i++) await relay.PublishAsync(publisher, 7, i);
        var radio = await relay.RadioAsync();
        await radio.SubscribeAsync();
        var web = await relay.WebAsync();

        var answer = await web.AskAsync(new RelayRequest { Op = RelayOps.Fetch, Conversation = TestRelay.Fast.ToString() });
        Assert.Equal(3, answer.Count);
        await relay.SentinelAsync(publisher, radio);

        Assert.All(radio.Snapshot(), m => Assert.Equal(TestRelay.TopicOf("Sentinel"), m.Topic));
        Assert.Equal(3, web.Mesh().Length); // the asking session got it
    }

    [Fact]
    public async Task RadioSafety_RelayRequestsAreNeverForwarded()
    {
        await using var relay = await TestRelay.StartAsync();
        var asker = await relay.WebAsync();
        var other = await relay.WebAsync();
        var radio = await relay.RadioAsync();
        await asker.SubscribeAsync(); await other.SubscribeAsync(); await radio.SubscribeAsync();

        await asker.AskAsync(new RelayRequest { Op = RelayOps.Summary, Conversations = [TestRelay.Fast.ToString()] });
        await asker.AskAsync(new RelayRequest { Op = RelayOps.Fetch, Conversation = TestRelay.Fast.ToString() });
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

    // ---- Fetch ----

    [Fact]
    public async Task Fetch_ReturnsTheNewestPageOldestFirst_ThenTheAnswer()
    {
        await using var relay = await TestRelay.StartAsync();
        var publisher = await relay.WebAsync();
        var times = new List<long>();
        for (uint i = 1; i <= 5; i++) { await relay.PublishAsync(publisher, 100 + i, i); times.Add(RelayWire.ToUnixMs(relay.Store.NowUtc)); }

        var web = await relay.WebAsync();
        var answer = await web.AskAsync(new RelayRequest { Op = RelayOps.Fetch, Conversation = TestRelay.Fast.ToString(), Limit = 3 });

        var log = web.Snapshot();
        Assert.Equal(4, log.Length);
        Assert.Equal(new uint[] { 103, 104, 105 }, log.Take(3).Select(m => m.From)); // newest three, oldest first
        Assert.Equal(times.Skip(2).Select(t => t.ToString()), log.Take(3).Select(m => m.RelayTime));
        Assert.All(log.Take(3), m => { Assert.Equal("1", m.Replay); Assert.Equal(TestRelay.TopicOf(), m.Topic); });
        Assert.Equal(RelayProtocol.ResponseTopic, log[3].Topic); // the answer comes after every packet

        Assert.Null(answer.Error);
        Assert.Equal(3, answer.Count);
        Assert.True(answer.More);
        Assert.Equal(times[2], answer.OldestMs);
        Assert.Equal(times[4], answer.NewestMs);
        Assert.True(answer.Status!.Stored);
        Assert.True(answer.Status.Kept);
    }

    [Fact]
    public async Task Fetch_SinceAndBefore_PageThroughTheHistory()
    {
        await using var relay = await TestRelay.StartAsync();
        var publisher = await relay.WebAsync();
        var times = new List<long>();
        for (uint i = 1; i <= 5; i++) { await relay.PublishAsync(publisher, 100 + i, i); times.Add(RelayWire.ToUnixMs(relay.Store.NowUtc)); }
        var web = await relay.WebAsync();
        var conv = TestRelay.Fast.ToString();

        var newer = await web.AskAsync(new RelayRequest { Op = RelayOps.Fetch, Conversation = conv, SinceMs = times[2] }); // the gap after packet 3
        Assert.Equal(2, newer.Count);
        Assert.False(newer.More);

        var older = await web.AskAsync(new RelayRequest { Op = RelayOps.Fetch, Conversation = conv, BeforeMs = times[2], Limit = 1 }); // "load earlier"
        Assert.Equal(1, older.Count);
        Assert.True(older.More);
        Assert.Equal(times[1], older.OldestMs);

        Assert.Equal(new uint[] { 104, 105, 102 }, web.Mesh().Select(m => m.From));
    }

    [Fact]
    public async Task Fetch_OfAChannelThatIsNotKept_AnswersNotStoredWithNothing()
    {
        await using var relay = await TestRelay.StartAsync();
        var web = await relay.WebAsync();
        var answer = await web.AskAsync(new RelayRequest { Op = RelayOps.Fetch, Conversation = "ch:9:Other" });
        Assert.Null(answer.Error);
        Assert.Equal(0, answer.Count);
        Assert.False(answer.Status!.Stored);
        Assert.Empty(web.Mesh());
    }

    [Fact]
    public async Task Fetch_WithADefaultLimit_ReturnsAThreadPage()
    {
        await using var relay = await TestRelay.StartAsync();
        for (uint i = 1; i <= RelayProtocol.ThreadPageSize + 20; i++) relay.Store.Add(TestRelay.TopicOf(), HistoryEnvelope.Build(7, i), true);
        var web = await relay.WebAsync();
        var answer = await web.AskAsync(new RelayRequest { Op = RelayOps.Fetch, Conversation = TestRelay.Fast.ToString() });
        Assert.Equal(RelayProtocol.ThreadPageSize, answer.Count);
        Assert.True(answer.More);
    }

    [Fact]
    public async Task ASecondFetchWhileOneIsInFlight_GetsBusy()
    {
        // Queue room 0 stalls the first fetch, so the second arrives while it is in flight.
        await using var relay = await TestRelay.StartAsync(tune: h => { h.QueueLimit = 0; h.StallTimeout = TimeSpan.FromSeconds(1); });
        relay.Store.Add(TestRelay.TopicOf(), HistoryEnvelope.Build(7, 1), true);
        var web = await relay.WebAsync();
        var conv = TestRelay.Fast.ToString();
        await web.SendAsync(new RelayRequest { Op = RelayOps.Fetch, Id = "a", Conversation = conv });
        await web.SendAsync(new RelayRequest { Op = RelayOps.Fetch, Id = "b", Conversation = conv });

        await web.WaitForAsync(r => r.Id == "a");
        await web.WaitForAsync(r => r.Id == "b");
        var answers = web.Responses().Select(r => r.Response!).ToArray();
        Assert.Equal(2, answers.Length);
        Assert.All(answers, a => Assert.Equal(RelayErrors.Busy, a.Error));
        Assert.Null(answers[0].Count);    // refused at once: another one was in flight
        Assert.Equal(0, answers[1].Count); // the one in flight was given up (the client was not draining), with what it delivered
        Assert.Empty(web.Mesh());
    }

    [Fact]
    public async Task ALargeFetch_IsPacedToTheClient_SoNothingIsDropped()
    {
        // The broker queue drops the oldest message when full; the fetch waits for room instead of overfilling it.
        await using var relay = await TestRelay.StartAsync(maxPending: RelayRequestHandler.MaxQueued * 2);
        for (uint i = 1; i <= 3000; i++) relay.Store.Add(TestRelay.TopicOf(), HistoryEnvelope.Build(i, i), true);
        var web = await relay.WebAsync();
        var answer = await web.AskAsync(new RelayRequest { Op = RelayOps.Fetch, Conversation = TestRelay.Fast.ToString(), Limit = RelayProtocol.MaxFetchLimit });
        Assert.Equal(RelayProtocol.MaxFetchLimit, answer.Count);
        Assert.Equal(Enumerable.Range(1001, 2000).Select(i => (uint)i), web.Mesh().Select(m => m.From));
    }

    [Fact]
    public async Task BadRequests_AreAnsweredWithAnError()
    {
        await using var relay = await TestRelay.StartAsync();
        var web = await relay.WebAsync();
        await web.Client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(RelayProtocol.RequestTopic).WithPayload("not json"u8.ToArray()).Build());
        await web.Client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(RelayProtocol.RequestTopic).WithPayload(new byte[RelayProtocol.MaxRequestBytes + 1]).Build());
        Assert.Equal(RelayErrors.BadRequest, (await web.AskAsync(new RelayRequest { Op = RelayOps.Fetch, Conversation = "nonsense" })).Error);
        Assert.Equal(RelayErrors.Unknown, (await web.AskAsync(new RelayRequest { Op = "history.explode" })).Error);
        for (var i = 0; i < 100 && web.Responses().Length < 4; i++) await Task.Delay(20);
        Assert.Equal(4, web.Responses().Length);
        Assert.Equal(RelayErrors.BadRequest, web.Responses()[0].Response!.Error);
        Assert.Equal(RelayErrors.BadRequest, web.Responses()[1].Response!.Error);
    }

    // ---- Summary, watch ----

    [Fact]
    public async Task Summary_CountsNewerPackets_AfterTheSeenTime_AndSkipsBadNames()
    {
        await using var relay = await TestRelay.StartAsync();
        var publisher = await relay.WebAsync();
        var times = new List<long>();
        for (uint i = 1; i <= 5; i++) { await relay.PublishAsync(publisher, 100 + i, i); times.Add(RelayWire.ToUnixMs(relay.Store.NowUtc)); }
        var web = await relay.WebAsync();
        var fast = TestRelay.Fast.ToString();

        var answer = await web.AskAsync(new RelayRequest
        {
            Op = RelayOps.Summary,
            Conversations = [fast, "garbage", "ch:9:Other"],
            SeenMs = new Dictionary<string, long> { [fast] = times[2] },
        });

        Assert.Equal(2, answer.Statuses!.Length); // "garbage" skipped
        var f = answer.Statuses.Single(s => s.Conversation == fast);
        Assert.Equal(2, f.Newer);
        Assert.Equal(times[4], f.NewestMs);
        Assert.True(f.Stored && f.Kept);
        var other = answer.Statuses.Single(s => s.Conversation == "ch:9:Other");
        Assert.False(other.Stored);
        Assert.Equal(0, other.Newer);

        var unseen = await web.AskAsync(new RelayRequest { Op = RelayOps.Summary, Conversations = [fast] });
        Assert.Equal(5, unseen.Statuses!.Single().Newer);
    }

    [Fact]
    public async Task Summary_NeverCountsTheAskersOwnPackets_AsNewer()
    {
        await using var relay = await TestRelay.StartAsync();
        var me = TestIdentity.Create();
        var mine = await relay.WebAsync(me);
        var them = TestIdentity.Create();
        var other = await relay.WebAsync(them);
        await relay.PublishAsync(other, them.Node, 1);
        await relay.PublishAsync(mine, me.Node, 2); // my own message is the last one in the thread
        await relay.PublishAsync(mine, me.Node, 3);
        var fast = TestRelay.Fast.ToString();

        var forMe = await mine.AskAsync(new RelayRequest { Op = RelayOps.Summary, Conversations = [fast] });
        Assert.Equal(1, forMe.Statuses!.Single().Newer); // only the other node's packet is news to me

        var forSomeoneElse = await other.AskAsync(new RelayRequest { Op = RelayOps.Summary, Conversations = [fast] });
        Assert.Equal(2, forSomeoneElse.Statuses!.Single().Newer); // its own packet is left out, mine count

        var seenAll = await mine.AskAsync(new RelayRequest
        {
            Op = RelayOps.Summary, Conversations = [fast],
            SeenMs = new Dictionary<string, long> { [fast] = RelayWire.ToUnixMs(relay.Store.NowUtc) - 90_000 }, // seen up to the other node's packet
        });
        Assert.Equal(0, seenAll.Statuses!.Single().Newer); // no dot for a thread whose last messages are my own
    }

    [Fact]
    public async Task Watch_PushesStatus_WhenAnAdminKeepsOrUnkeeps_AndStopsWhenAsked()
    {
        var admin = TestIdentity.Create();
        await using var relay = await TestRelay.StartAsync(admin: new RelayAdminOptions { AdminKeys = [admin.PublicKeyBase64] });
        var adminProbe = await relay.WebAsync(admin);
        var watcher = await relay.WebAsync();
        var hiking = Hiking.ToString();

        var first = await watcher.AskAsync(new RelayRequest { Op = RelayOps.Watch, Conversation = hiking });
        Assert.False(first.Status!.Stored);

        await adminProbe.AskAsync(new RelayRequest { Op = RelayOps.AdminKeep, Conversation = hiking });
        var kept = await watcher.WaitForAsync(r => r.Op == RelayOps.Status && r.Status!.Stored);
        Assert.Null(kept.Id);
        Assert.True(kept.Status!.Kept);

        await adminProbe.AskAsync(new RelayRequest { Op = RelayOps.AdminUnkeep, Conversation = hiking });
        await watcher.WaitForAsync(r => r.Op == RelayOps.Status && !r.Status!.Stored);

        // Only the one watched conversation is pushed, and nothing after the watch is stopped.
        await watcher.AskAsync(new RelayRequest { Op = RelayOps.Watch }); // stop
        var before = watcher.Responses().Length;
        await adminProbe.AskAsync(new RelayRequest { Op = RelayOps.AdminKeep, Conversation = hiking });
        await watcher.AskAsync(new RelayRequest { Op = RelayOps.Summary, Conversations = [hiking] });
        Assert.Equal(before + 1, watcher.Responses().Length); // just the summary answer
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
}
