using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using RelayMessenger.Server.Relay.Settings;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Relay.UnitTests;

/// <summary>
/// What a web app sends on <c>msh/</c> (docs/approvals-contract.md §2, §3, §9): everything on a relay alone; only what Relay Services
/// says an admin has approved where it is registered, also while it is down. A radio's packets always pass, and nobody is asked.
/// </summary>
public class BroadcastApprovalTests
{
    private const string Hikers = "Hikers";
    private const byte Hash = 113;
    private const uint Radio = 0x00002601;
    private static readonly string AboutHikers = FakeRelayServices.AboutChannel(Hikers, Hash);

    private static async Task<Probe> ListeningRadioAsync(TestRelay relay)
    {
        var radio = await relay.RadioAsync(version: MqttProtocolVersion.V500);
        await radio.SubscribeAsync("msh/#", MqttQualityOfServiceLevel.AtLeastOnce);
        return radio;
    }

    private static Task<MqttClientPublishResult> SendAsync(Probe from, string channel, byte[] envelope)
        => from.Client.PublishBinaryAsync(TestRelay.TopicOf(channel), envelope, MqttQualityOfServiceLevel.AtLeastOnce);

    private static Task<MqttClientPublishResult> TextAsync(Probe from, uint id, string channel = Hikers, uint to = uint.MaxValue)
        => SendAsync(from, channel, TestEnvelope.Build(from.Identity!.Node, id, channel, Hash, to));

    private static byte[] Sealed(uint from, uint id, uint to = Radio) => TestEnvelope.Build(from, id, MeshTopic.PkiChannel, 0, to);

    private static string? Reason(MqttClientPublishResult result)
        => result.UserProperties?.SingleOrDefault(p => p.Name == RelayProtocol.BroadcastRefusalProperty)?.ReadValueAsString();

    private static void AssertPassed(MqttClientPublishResult result) => Assert.Equal((MqttClientPublishReasonCode.Success, null), (result.ReasonCode, Reason(result)));
    private static void AssertRefused(string? why, MqttClientPublishResult result) => Assert.Equal((MqttClientPublishReasonCode.NotAuthorized, why), (result.ReasonCode, Reason(result)));

    /// <summary>What reached the listener before a radio's live packet that is sent now.</summary>
    private static async Task<Received[]> ReceivedByAsync(TestRelay relay, Probe listener)
    {
        await relay.SentinelAsync(await relay.RadioAsync(), listener);
        return [.. listener.Mesh().Where(m => m.Topic != TestRelay.TopicOf("Sentinel"))];
    }

    /// <summary>Holds every question until the test lets it be answered with a yes.</summary>
    private static ConcurrentDictionary<int, TaskCompletionSource> HoldAnswers(FakeRelayServices services)
    {
        var held = new ConcurrentDictionary<int, TaskCompletionSource>();
        var next = -1;
        services.Answer = async _ =>
        {
            await held.GetOrAdd(Interlocked.Increment(ref next), _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            return true;
        };
        return held;
    }

    private static async Task LetGoAsync(ConcurrentDictionary<int, TaskCompletionSource> held, int question)
    {
        for (var i = 0; i < 250 && !held.ContainsKey(question); i++) await Task.Delay(20);
        held[question].SetResult();
    }

    // ---- A relay alone ----

    [Fact]
    public async Task ARelayAlone_PassesWhateverAWebAppSends_AndItsConnackSaysNothingOfApproval()
    {
        await using var relay = await TestRelay.StartAsync();
        var radio = await ListeningRadioAsync(relay);
        var web = await relay.WebAsync();
        Assert.Null(TestRelay.Property(web.Ack, RelayProtocol.BroadcastApprovalProperty));

        AssertPassed(await TextAsync(web, 1));
        AssertPassed(await SendAsync(web, "PKI", Sealed(web.Identity!.Node, 2)));
        // As before: the envelope is not looked at, and a sender's number proves nothing.
        AssertPassed(await SendAsync(web, "PKI", Sealed(99, 3)));
        AssertPassed(await SendAsync(web, Hikers, Proto.Envelope(Proto.Packet(id: 4), "Ridge")));
        AssertPassed(await SendAsync(web, Hikers, Proto.Envelope(Proto.Packet(id: 5, payload: Proto.Open))));

        Assert.Equal(5, (await ReceivedByAsync(relay, radio)).Length);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task ARelayThatDoesNotAsk_PassesEverything_AndWarnsAtItsStartWhenItHasRelayServices(bool hasServices)
    {
        await using var relay = await TestRelay.StartAsync(hasServices: hasServices);

        Assert.Equal(hasServices ? 1 : 0, relay.Log.Snapshot().Count(l => l.Level == LogLevel.Warning && l.Text.Contains("nothing is administered")));
        AssertPassed(await TextAsync(await relay.WebAsync(), 1));
    }

    [Fact]
    public async Task ARegisteredRelay_DoesNotWarn()
    {
        await using var services = await FakeRelayServices.StartAsync();
        await using var relay = await services.RegisteredRelayAsync();
        Assert.DoesNotContain(relay.Log.Snapshot(), l => l.Level >= LogLevel.Warning);
    }

    // ---- Yes and no ----

    [Fact]
    public async Task AnApprovedChannel_Passes_AndTheQuestionNamesTheChannelAndNothingElse()
    {
        await using var services = await FakeRelayServices.StartAsync();
        services.Approve(AboutHikers);
        await using var relay = await services.RegisteredRelayAsync();
        var radio = await ListeningRadioAsync(relay);
        var web = await relay.WebAsync();

        AssertPassed(await TextAsync(web, 1));

        var got = Assert.Single(await ReceivedByAsync(relay, radio));
        Assert.Equal(TestEnvelope.Build(web.Identity!.Node, 1, Hikers, Hash), got.Payload);
        Assert.Equal((RelayProperties.SourceWebProven, web.Identity.PublicKeyBase64), (got.Source, got.Key));
        Assert.Equal(["""{"channel":"Hikers","hash":113}"""], services.Questions);
    }

    [Fact]
    public async Task AChannelNobodyApproved_IsRefused_WithTheReason_AndTheLogNamesClientAndChannel()
    {
        await using var services = await FakeRelayServices.StartAsync();
        services.Approve(FakeRelayServices.AboutChannel("Ridge", Hash));      // another name
        services.Approve(FakeRelayServices.AboutChannel(Hikers, Hash + 1));   // another key
        await using var relay = await services.RegisteredRelayAsync();
        var radio = await ListeningRadioAsync(relay);
        var other = await relay.WebAsync();
        await other.SubscribeAsync();
        var web = await relay.WebAsync();

        AssertRefused(RelayProtocol.BroadcastNotApproved, await TextAsync(web, 1));

        Assert.Empty(await ReceivedByAsync(relay, radio));
        Assert.DoesNotContain(other.Mesh(), m => m.Topic == TestRelay.TopicOf(Hikers)); // the relay sends it to nobody: the app sends it Direct
        Assert.True(web.Client.IsConnected);
        Assert.Contains(relay.Log.Snapshot(), l => l.Level == LogLevel.Information && l.Text.Contains(web.Client.Options.ClientId) && l.Text.Contains(Hikers));
    }

    [Fact]
    public async Task AnApprovalGivenOrTakenBack_HoldsFromTheNextPacket()
    {
        await using var services = await FakeRelayServices.StartAsync();
        await using var relay = await services.RegisteredRelayAsync();
        var radio = await ListeningRadioAsync(relay);
        var web = await relay.WebAsync();

        AssertRefused(RelayProtocol.BroadcastNotApproved, await TextAsync(web, 1));
        services.Approve(AboutHikers);
        AssertPassed(await TextAsync(web, 1)); // the very same bytes: a refused packet is not remembered
        services.Withdraw(AboutHikers);
        AssertRefused(RelayProtocol.BroadcastNotApproved, await TextAsync(web, 2));

        Assert.Equal(1u, Assert.Single(await ReceivedByAsync(relay, radio)).Id());
        Assert.Equal(3, services.Questions.Length); // each time anew
    }

    [Fact]
    public async Task APacketToOneNode_OnAChannelsTopic_IsAskedAboutByItsChannelAlone()
    {
        await using var services = await FakeRelayServices.StartAsync();
        await using var relay = await services.RegisteredRelayAsync();
        var web = await relay.WebAsync();
        services.Approve(FakeRelayServices.AboutMessage(web.Identity!, Radio)); // the conversation with that node opens no channel

        AssertRefused(RelayProtocol.BroadcastNotApproved, await TextAsync(web, 1, to: Radio));
        services.Approve(AboutHikers);
        AssertPassed(await TextAsync(web, 1, to: Radio));

        Assert.Equal([AboutHikers, AboutHikers], services.Questions);
    }

    [Fact]
    public async Task AnUnprovenSession_IsHeldToTheSameApproval_AndStampedAsBefore()
    {
        // An approval is about the channel, not the sender.
        await using var services = await FakeRelayServices.StartAsync();
        await using var relay = await services.RegisteredRelayAsync();
        var radio = await ListeningRadioAsync(relay);
        var web = await relay.WebAsync(TestIdentity.Create().Impersonating(TestIdentity.Create()));

        AssertRefused(RelayProtocol.BroadcastNotApproved, await TextAsync(web, 1));
        services.Approve(AboutHikers);
        AssertPassed(await TextAsync(web, 1));

        var got = Assert.Single(await ReceivedByAsync(relay, radio));
        Assert.Equal(RelayProperties.SourceWeb, got.Source);
        Assert.Null(got.Key);
    }

    // ---- A sealed message to one person ----

    [Fact]
    public async Task ASealedMessage_IsAskedAboutUnderTheKeyItsSessionProved()
    {
        await using var services = await FakeRelayServices.StartAsync();
        await using var relay = await services.RegisteredRelayAsync();
        var radio = await ListeningRadioAsync(relay);
        // Two people whose keys have one node number: the packet cannot tell them apart, the session does.
        var (approved, twin) = (await relay.WebAsync(WebDirect.SameNodeOne), await relay.WebAsync(WebDirect.SameNodeTwo));
        services.Approve(FakeRelayServices.AboutMessage(WebDirect.SameNodeOne, Radio));

        AssertRefused(RelayProtocol.BroadcastNotApproved, await SendAsync(twin, "PKI", Sealed(WebDirect.SameNodeTwo.Node, 1)));
        AssertPassed(await SendAsync(approved, "PKI", Sealed(WebDirect.SameNodeOne.Node, 2)));
        AssertRefused(RelayProtocol.BroadcastNotApproved, await SendAsync(approved, "PKI", Sealed(WebDirect.SameNodeOne.Node, 3, to: Radio + 1)));

        Assert.Equal(2u, Assert.Single(await ReceivedByAsync(relay, radio)).Id());
        Assert.Equal([FakeRelayServices.AboutMessage(WebDirect.SameNodeTwo, Radio), FakeRelayServices.AboutMessage(WebDirect.SameNodeOne, Radio),
            FakeRelayServices.AboutMessage(WebDirect.SameNodeOne, Radio + 1)], services.Questions);
        Assert.EndsWith("\"to\":\"!00002601\"}", services.Questions[0]);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task ASealedMessage_UnderAnotherNodesNumber_OrAnUnprovenKey_IsRefusedWithoutAQuestionOrAReason(bool proven)
    {
        await using var services = await FakeRelayServices.StartAsync();
        services.Answer = _ => Task.FromResult<bool?>(true);
        await using var relay = await services.RegisteredRelayAsync();
        var radio = await ListeningRadioAsync(relay);
        var other = TestIdentity.Create();
        var web = await relay.WebAsync(proven ? null : TestIdentity.Create().Impersonating(other)); // claims the other's key, and its node

        AssertRefused(null, await SendAsync(web, "PKI", Sealed(other.Node, 1)));

        Assert.Empty(await ReceivedByAsync(relay, radio));
        Assert.Empty(services.Questions);
    }

    // ---- The envelope says what its topic says ----

    [Theory, MemberData(nameof(BroadcastEnvelopeTests.Refused), MemberType = typeof(BroadcastEnvelopeTests))]
    public async Task AnEnvelopeThatIsOpen_OrIsNotItsTopics_IsRefusedWithoutAQuestionOrAReason(string what, string channel, byte[] envelope)
    {
        await using var services = await FakeRelayServices.StartAsync();
        services.Answer = _ => Task.FromResult<bool?>(true); // everything is approved, and still
        await using var relay = await services.RegisteredRelayAsync();
        var radio = await ListeningRadioAsync(relay);
        var web = await relay.WebAsync();

        AssertRefused(null, await SendAsync(web, channel, envelope));

        Assert.True((await ReceivedByAsync(relay, radio)).Length == 0, what);
        Assert.Empty(services.Questions);
    }

    [Fact]
    public async Task TodaysRefusals_CarryNoReason_AndCauseNoQuestion()
    {
        await using var services = await FakeRelayServices.StartAsync();
        await using var relay = await services.RegisteredRelayAsync(new RateLimitOptions { Web = new RateLimitRule { PermitsPerSecond = 0.05, Burst = 3 } });
        var web = await relay.WebAsync();
        Task<MqttClientPublishResult> Send(string topic, int length = 40) => web.Client.PublishBinaryAsync(topic, new byte[length], MqttQualityOfServiceLevel.AtLeastOnce);

        AssertRefused(null, await Send("other/topic"));
        AssertRefused(null, await Send("msh/US/2/json/mqtt/!a1b2c3d4"));
        AssertRefused(null, await Send(TestRelay.TopicOf(Hikers), MeshTopic.MaxPayloadLength + 1));
        MqttClientPublishResult? over = null; // the limit comes before everything
        try { over = await TextAsync(web, 1); } catch (Exception) { /* the disconnect came first */ }

        Assert.True(over is null || (over.ReasonCode, Reason(over)) == (MqttClientPublishReasonCode.QuotaExceeded, null));
        Assert.Empty(services.Questions);
    }

    // ---- No answer ----

    [Fact]
    public async Task WhileRelayServicesIsDown_NothingAWebAppSendsPasses_ButRadiosAndDirectGoOn()
    {
        var services = await FakeRelayServices.StartAsync();
        services.Approve(AboutHikers);
        await using var relay = await services.RegisteredRelayAsync();
        var radio = await ListeningRadioAsync(relay);
        var (ann, ben) = (await relay.WebAsync(), await relay.SessionAsync(TestIdentity.Create()));
        var channel = WebDirect.Channel(Hikers);
        await ann.JoinAsync(channel);
        await ben.JoinAsync(channel);
        AssertPassed(await TextAsync(ann, 1));
        await services.DisposeAsync();

        AssertRefused(RelayProtocol.BroadcastUnchecked, await TextAsync(ann, 2));
        AssertRefused(RelayProtocol.BroadcastUnchecked, await SendAsync(ann, "PKI", Sealed(ann.Identity!.Node, 3)));
        Assert.Equal("1", TestRelay.Property((await relay.WebAsync()).Ack, RelayProtocol.BroadcastApprovalProperty)); // the rule holds, and the app is told
        AssertPassed(await ann.SendAsync(WebDirect.Topic(WebTopic.Text, ben.Identity!, ann.Identity)));
        AssertPassed(await ann.SendAsync(WebDirect.Topic(WebTopic.Text, channel, ann.Identity)));
        AssertPassed(await SendAsync(await relay.RadioAsync(version: MqttProtocolVersion.V500), Hikers, TestEnvelope.Build(9, 4, Hikers, Hash)));

        Assert.Equal([1u, 4u], (await ReceivedByAsync(relay, radio)).Select(m => m.Id()));
        await ben.WaitForWebAsync(2);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task WithNobodyConnected_OrNoKeySet_EveryBroadcastIsRefused_AndTheRelayRunsOnForTheRadios(bool hasKey)
    {
        var log = new CapturingLogger();
        await using var endpoint = await TestApprovalEndpoint.StartAsync(log: log, hasKey: hasKey);
        await using var relay = await TestRelay.StartAsync(approval: endpoint.Approval);
        var radio = await ListeningRadioAsync(relay);
        var web = await relay.WebAsync();

        Assert.Equal("1", TestRelay.Property(web.Ack, RelayProtocol.BroadcastApprovalProperty));
        for (uint i = 1; i <= 3; i++) AssertRefused(RelayProtocol.BroadcastUnchecked, await TextAsync(web, i));
        AssertPassed(await SendAsync(await relay.RadioAsync(version: MqttProtocolVersion.V500), Hikers, TestEnvelope.Build(9, 4, Hikers, Hash)));

        Assert.Equal(4u, Assert.Single(await ReceivedByAsync(relay, radio)).Id());
        Assert.Contains(log.Snapshot(), l => l.Level == LogLevel.Error);
    }

    [Fact]
    public async Task OnceRelayServicesIsBack_TheNextPacketIsAskedAboutAgain()
    {
        var services = await FakeRelayServices.StartAsync(await TestApprovalEndpoint.StartAsync());
        await using var endpoint = services.Relay;
        await using var relay = await services.RegisteredRelayAsync();
        var radio = await ListeningRadioAsync(relay);
        var web = await relay.WebAsync();
        await services.DisposeAsync();
        AssertRefused(RelayProtocol.BroadcastUnchecked, await TextAsync(web, 1));

        await using var back = await FakeRelayServices.StartAsync(endpoint);
        AssertRefused(RelayProtocol.BroadcastNotApproved, await TextAsync(web, 1));
        back.Approve(AboutHikers);
        AssertPassed(await TextAsync(web, 1));
        Assert.Equal(1u, Assert.Single(await ReceivedByAsync(relay, radio)).Id());
    }

    [Fact]
    public async Task ASlowAnswer_HoldsUpThatOneClient_AndNobodyElse()
    {
        await using var services = await FakeRelayServices.StartAsync();
        var held = HoldAnswers(services);
        await using var relay = await services.RegisteredRelayAsync();
        var radio = await ListeningRadioAsync(relay);
        var (slow, other) = (await relay.WebAsync(), await relay.WebAsync());

        var waiting = TextAsync(slow, 1);
        await services.WaitForQuestionsAsync(1);
        var passed = TextAsync(other, 2);
        await services.WaitForQuestionsAsync(2);
        await LetGoAsync(held, 1);
        AssertPassed(await passed); // a web app, a radio and a new session are served meanwhile
        await relay.SentinelAsync(await relay.RadioAsync(), radio);

        Assert.False(waiting.IsCompleted);
        await LetGoAsync(held, 0);
        AssertPassed(await waiting);
        await radio.WaitForMeshAsync(3);
        // Stamped when it is passed on, so the relay's times stay in the order in which the packets went out.
        Assert.Equal([2u, 0xEEEFu, 1u], radio.Mesh().Select(m => m.Id()));
        Assert.Equal(radio.Mesh().Select(m => long.Parse(m.RelayTime!)).Order(), radio.Mesh().Select(m => long.Parse(m.RelayTime!)));
    }

    // ---- A packet that is sent again ----

    [Fact]
    public async Task APacketThatWasPassedOn_IsConfirmedWithoutAQuestion_WhenItIsSentAgain_AlsoWhileRelayServicesIsDown()
    {
        var services = await FakeRelayServices.StartAsync();
        services.Approve(AboutHikers);
        await using var relay = await services.RegisteredRelayAsync();
        var radio = await ListeningRadioAsync(relay);
        var me = TestIdentity.Create();
        AssertPassed(await TextAsync(await relay.WebAsync(me), 1));

        services.Withdraw(AboutHikers);
        AssertPassed(await TextAsync(await relay.WebAsync(me), 1)); // the radios have it, whatever holds now
        Assert.Single(services.Questions);
        await services.DisposeAsync();
        AssertPassed(await TextAsync(await relay.WebAsync(me), 1));

        Assert.Single(await ReceivedByAsync(relay, radio));
    }

    [Theory, InlineData(0, 1), InlineData(1, 0)]
    public async Task RadioSafety_APacketSentAgain_WhileItsFirstCopyWaitsForAnAnswer_GoesOnTheAirOnce(int first, int second)
    {
        // The link dies while the relay waits, and the app sends the same bytes on a new connection. Both copies then get a yes. Whichever
        // comes second is a repeat: a radio would get an old packet otherwise.
        await using var services = await FakeRelayServices.StartAsync();
        var held = HoldAnswers(services);
        await using var relay = await services.RegisteredRelayAsync();
        var radio = await ListeningRadioAsync(relay);
        var me = TestIdentity.Create();
        var copies = new Task<MqttClientPublishResult>[2];
        for (var i = 0; i < 2; i++)
        {
            copies[i] = TextAsync(await relay.WebAsync(me), 1);
            await services.WaitForQuestionsAsync(i + 1);
        }

        await LetGoAsync(held, first);
        AssertPassed(await copies[first]);
        await LetGoAsync(held, second);
        AssertPassed(await copies[second]); // confirmed, so the app stops sending it

        Assert.Single(await ReceivedByAsync(relay, radio));
    }

    // ---- A Will message ----

    [Theory, InlineData(true), InlineData(false)]
    public async Task AWillMessageOfAWebApp_IsAskedAboutAsAnyPacket(bool approved)
    {
        await using var services = await FakeRelayServices.StartAsync();
        if (approved) services.Approve(AboutHikers);
        await using var relay = await services.RegisteredRelayAsync();
        var radio = await ListeningRadioAsync(relay);
        var me = TestIdentity.Create();
        var client = new MqttClientFactory().CreateMqttClient();
        await client.ConnectAsync(WebDirect.WithWill(relay.Port, me, TestRelay.TopicOf(Hikers), TestEnvelope.Build(me.Node, 1, Hikers, Hash)));

        client.Dispose(); // the socket closes without a DISCONNECT, so the broker publishes the Will
        await services.WaitForQuestionsAsync(1);
        if (approved) await radio.WaitForMeshAsync(1);
        else for (var i = 0; i < 250 && !relay.Log.Snapshot().Any(l => l.Text.Contains("Refused a broadcast")); i++) await Task.Delay(20);

        Assert.Equal(approved ? 1 : 0, (await ReceivedByAsync(relay, radio)).Length);
        Assert.Equal([AboutHikers], services.Questions);
    }

    // ---- Direct, and radios ----

    [Fact]
    public async Task WhatIsSentDirect_CausesNoQuestion()
    {
        await using var services = await FakeRelayServices.StartAsync();
        await using var relay = await services.RegisteredRelayAsync();
        var (ann, ben) = (await relay.WebAsync(), await relay.SessionAsync(TestIdentity.Create()));
        var channel = WebDirect.Channel(Hikers);
        await ann.JoinAsync(channel);
        await ben.JoinAsync(channel);

        AssertPassed(await ann.SendAsync(WebDirect.Topic(WebTopic.Text, ben.Identity!, ann.Identity!)));
        AssertPassed(await ann.SendAsync(WebDirect.Topic(WebTopic.Text, channel, ann.Identity!)));

        await ben.WaitForWebAsync(2);
        Assert.Empty(services.Questions);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task WhateverARadioSends_Passes_AndNobodyIsAsked(bool servicesUp)
    {
        var services = await FakeRelayServices.StartAsync();
        await using var relay = await services.RegisteredRelayAsync();
        if (!servicesUp) await services.DisposeAsync();
        var listener = await ListeningRadioAsync(relay);
        var radio = await relay.RadioAsync(version: MqttProtocolVersion.V500);
        Assert.Null(TestRelay.Property(radio.Ack, RelayProtocol.BroadcastApprovalProperty)); // a radio is told nothing
        (string Topic, byte[] Payload)[] sent =
        [
            (TestRelay.TopicOf(Hikers), TestEnvelope.Build(9, 1, Hikers, Hash)),
            (TestRelay.TopicOf(Hikers), TestEnvelope.Build(9, 1, Hikers, Hash)), // again: the firmware's own retry
            (TestRelay.TopicOf(Hikers), TestEnvelope.Build(9, 2, Hikers, Hash, to: Radio)),
            (TestRelay.TopicOf("PKI"), Sealed(9, 3)),
            (TestRelay.TopicOf(Hikers), Proto.Envelope(Proto.Packet(id: 4, payload: Proto.Open))), // a gateway with its MQTT encryption off
            (TestRelay.TopicOf(Hikers), Proto.Envelope(Proto.Packet(id: 5), "Ridge")),
            (TestRelay.TopicOf(Hikers), Encoding.UTF8.GetBytes("no envelope")),
            ("msh/US/2/json/LongFast/!a1b2c3d4", "{}"u8.ToArray()),
            ("msh/US/2/map/", [1]),
        ];

        foreach (var (topic, payload) in sent)
            Assert.Null(Reason(await radio.Client.PublishBinaryAsync(topic, payload, MqttQualityOfServiceLevel.AtLeastOnce)));

        Assert.Equal(sent.Select(s => s.Topic), (await ReceivedByAsync(relay, listener)).Select(m => m.Topic));
        Assert.True(radio.Client.IsConnected);
        Assert.Empty(services.Questions);
        await services.DisposeAsync();
    }

    [Fact]
    public async Task TheConnack_SaysThatBroadcastNeedsAnApproval_OnlyToWebSessions()
    {
        await using var services = await FakeRelayServices.StartAsync();
        await using var relay = await services.RegisteredRelayAsync();
        Assert.Equal("1", TestRelay.Property((await relay.WebAsync()).Ack, RelayProtocol.BroadcastApprovalProperty));
        Assert.Null(TestRelay.Property((await relay.ServiceAsync()).Ack, RelayProtocol.BroadcastApprovalProperty));
        Assert.Null(TestRelay.Property((await relay.RadioAsync(version: MqttProtocolVersion.V500)).Ack, RelayProtocol.BroadcastApprovalProperty));
    }
}
