using System.Net;
using MQTTnet;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using RelayMessenger.Server.RelayBroker.UnitTests;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.UnitTests;

/// <summary>
/// The real relay with the real host registered, asking it on the connection it opened before anything a web app sends goes on <c>msh/</c>, to a radio
/// (docs/approvals-contract.md §9, "Together"). Each time nothing reaches a radio, the same test shows that it would have come.
/// </summary>
public sealed class TogetherTests
{
    private static Task<MqttClientPublishResult> SendAsync(Probe from, string channel, byte[] envelope)
        => from.Client.PublishBinaryAsync(TestRelay.TopicOf(channel), envelope, MqttQualityOfServiceLevel.AtLeastOnce);

    /// <summary>A sealed message from a web app to the node <paramref name="to"/>, on the <c>PKI</c> topic.</summary>
    private static byte[] Answer(Probe from, uint to, uint id) => TestEnvelope.Build(from.Identity!.Node, id, "PKI", 0, to);

    private static void AssertRefused(string reason, MqttClientPublishResult result)
    {
        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, result.ReasonCode);
        Assert.Equal(reason, result.UserProperties.Single(p => p.Name == RelayProtocol.BroadcastRefusalProperty).ReadValueAsString());
    }

    private static void AssertPassed(MqttClientPublishResult result) => Assert.Equal(MqttClientPublishReasonCode.Success, result.ReasonCode);

    /// <summary>A radio that records what the relay hands it, and another one to send the sentinel.</summary>
    private static async Task<(Probe Gateway, Probe Other)> RadiosAsync(ServicesStack stack)
    {
        var (gateway, other) = (await stack.Relay.RadioAsync(), await stack.Relay.RadioAsync());
        await gateway.SubscribeAsync();
        return (gateway, other);
    }

    private static uint _sentinel;

    /// <summary>
    /// What has reached the radio is exactly these, in this order. A radio's packet of its own is sent now and waited for: a session's
    /// messages arrive in order, so anything the relay passed on before would be there.
    /// </summary>
    private static async Task AssertReachedAsync((Probe Gateway, Probe Other) radios, params byte[][] expected)
    {
        var sentinel = TestEnvelope.Build(0xEEEE, Interlocked.Increment(ref _sentinel), "Sentinel", 1);
        await SendAsync(radios.Other, "Sentinel", sentinel);
        for (var i = 0; i < 250 && !radios.Gateway.Mesh().Any(m => m.Payload.SequenceEqual(sentinel)); i++) await Task.Delay(20);
        Assert.Contains(radios.Gateway.Mesh(), m => m.Payload.SequenceEqual(sentinel));
        Assert.Equal(expected, radios.Gateway.Mesh().Where(m => m.Topic != TestRelay.TopicOf("Sentinel")).Select(m => m.Payload));
    }

    [Fact]
    public async Task AnApproval_LetsTheNextPacketThroughToARadio_AndTakingItBackStopsTheNext()
    {
        await using var stack = await ServicesStack.StartAsync(registered: true);
        var channel = new TestChannel("Hiking");
        var user = TestIdentity.Create();
        var radios = await RadiosAsync(stack);
        var web = await stack.Relay.WebAsync(user);
        byte[] Text(uint id) => TestEnvelope.Build(user.Node, id, "Hiking", channel.Hash);

        AssertRefused(RelayProtocol.BroadcastNotApproved, await SendAsync(web, "Hiking", Text(1)));
        // Neither another service's approval nor an open request is one for Broadcast.
        await stack.ApproveAsync(user, ApprovalKinds.Notifications, channel.SidesFor(user));
        await stack.AskAsync(user, ApprovalKinds.Broadcast, channel.SidesFor(user), number: 1);
        AssertRefused(RelayProtocol.BroadcastNotApproved, await SendAsync(web, "Hiking", Text(1)));
        await AssertReachedAsync(radios);

        await stack.GrantAsync(user, ApprovalKinds.Broadcast, channel.ProofFor(user));
        AssertPassed(await SendAsync(web, "Hiking", Text(1))); // the same bytes that were refused
        await AssertReachedAsync(radios, Text(1));

        await stack.TakeBackAsync(ApprovalKinds.Broadcast, channel.ProofFor(user));
        AssertRefused(RelayProtocol.BroadcastNotApproved, await SendAsync(web, "Hiking", Text(2)));
        await AssertReachedAsync(radios, Text(1));
    }

    [Fact]
    public async Task ARadiosMessage_ReachesTheWebUser_AndTheAnswerPassesOnlyOnceThatConversationIsApproved()
    {
        await using var stack = await ServicesStack.StartAsync(registered: true);
        var (user, radioKey, otherKey) = (TestIdentity.Create(), TestIdentity.Create(), TestIdentity.Create());
        var channel = new TestChannel("Hiking");
        var radios = await RadiosAsync(stack);
        var web = await stack.Relay.WebAsync(user);
        await web.SubscribeAsync();

        var message = TestEnvelope.Build(radioKey.Node, 5, "PKI", 0, user.Node);
        await radios.Other.Client.PublishBinaryAsync(TestRelay.TopicOf("PKI"), message, MqttQualityOfServiceLevel.AtLeastOnce);
        await web.WaitForMeshAsync(1);
        Assert.Equal(message, Assert.Single(web.Mesh()).Payload);

        AssertRefused(RelayProtocol.BroadcastNotApproved, await SendAsync(web, "PKI", Answer(web, radioKey.Node, 1)));
        await stack.ApproveAsync(user, ApprovalKinds.Broadcast, [new ConversationProof(KeyedConversationId.Direct(user.PublicKey, otherKey.PublicKey).ToString())]);
        AssertRefused(RelayProtocol.BroadcastNotApproved, await SendAsync(web, "PKI", Answer(web, radioKey.Node, 1))); // another conversation
        await AssertReachedAsync(radios, message);

        await stack.ApproveAsync(user, ApprovalKinds.Broadcast, [new ConversationProof(KeyedConversationId.Direct(user.PublicKey, radioKey.PublicKey).ToString())]);
        AssertPassed(await SendAsync(web, "PKI", Answer(web, radioKey.Node, 1)));
        await AssertReachedAsync(radios, message, Answer(web, radioKey.Node, 1));

        // A packet to that one radio on a channel's topic (a NodeInfo) needs the channel: the conversation's approval does not open it.
        var toRadio = TestEnvelope.Build(user.Node, 2, "Hiking", channel.Hash, radioKey.Node);
        AssertRefused(RelayProtocol.BroadcastNotApproved, await SendAsync(web, "Hiking", toRadio));
        await AssertReachedAsync(radios, message, Answer(web, radioKey.Node, 1));
        await stack.ApproveAsync(user, ApprovalKinds.Broadcast, channel.SidesFor(user), number: 1);
        AssertPassed(await SendAsync(web, "Hiking", toRadio));
        await AssertReachedAsync(radios, message, Answer(web, radioKey.Node, 1), toRadio);
    }

    /// <summary>Firmware before 2.8 takes a radio's node number from its hardware address, not from its key (the plan, section 4.3).</summary>
    [Fact]
    public async Task ARadioFromBefore28_IsAnsweredOnceItsNumberIsNamed()
    {
        await using var stack = await ServicesStack.StartAsync(registered: true);
        var (user, radioKey) = (TestIdentity.Create(), TestIdentity.Create());
        const uint node = 0x1234ABCD;
        Assert.NotEqual(node, radioKey.Node);
        ConversationProof[] direct = [new(KeyedConversationId.Direct(user.PublicKey, radioKey.PublicKey).ToString())];
        var radios = await RadiosAsync(stack);
        var web = await stack.Relay.WebAsync(user);

        await stack.ApproveAsync(user, ApprovalKinds.Broadcast, direct);
        AssertRefused(RelayProtocol.BroadcastNotApproved, await SendAsync(web, "PKI", Answer(web, node, 1)));
        AssertPassed(await SendAsync(web, "PKI", Answer(web, radioKey.Node, 2))); // the approval is there: for the number of the key
        await AssertReachedAsync(radios, Answer(web, radioKey.Node, 2));

        // Naming the number is another request. Until its answer, what was approved goes on holding, and nothing more.
        Assert.Equal(ApprovalStates.Pending, (await stack.AskAsync(user, ApprovalKinds.Broadcast, direct, peerNode: "!1234abcd")).State);
        AssertRefused(RelayProtocol.BroadcastNotApproved, await SendAsync(web, "PKI", Answer(web, node, 1)));
        AssertPassed(await SendAsync(web, "PKI", Answer(web, radioKey.Node, 3)));
        await AssertReachedAsync(radios, Answer(web, radioKey.Node, 2), Answer(web, radioKey.Node, 3));

        await stack.GrantAsync(user, ApprovalKinds.Broadcast, direct[0]);
        AssertPassed(await SendAsync(web, "PKI", Answer(web, node, 1)));
        AssertPassed(await SendAsync(web, "PKI", Answer(web, radioKey.Node, 4))); // the radio is updated to 2.8: that number holds too
        await AssertReachedAsync(radios, Answer(web, radioKey.Node, 2), Answer(web, radioKey.Node, 3), Answer(web, node, 1), Answer(web, radioKey.Node, 4));
    }

    [Fact]
    public async Task WithRelayServicesStopped_NothingAWebAppSendsPassesOnMsh_ButARadiosTextAndADirectTextStillArrive()
    {
        await using var stack = await ServicesStack.StartAsync(registered: true);
        var channel = new TestChannel("Hiking");
        var (user, peer, radioKey) = (TestIdentity.Create(), TestIdentity.Create(), TestIdentity.Create());
        await stack.ApproveAsync(user, ApprovalKinds.Broadcast, channel.SidesFor(user), number: 1);
        await stack.ApproveAsync(user, ApprovalKinds.Broadcast, [new ConversationProof(KeyedConversationId.Direct(user.PublicKey, radioKey.PublicKey).ToString())]);
        var radios = await RadiosAsync(stack);
        var web = await stack.Relay.SessionAsync(user);
        var other = await stack.Relay.SessionAsync(peer);
        await web.JoinAsync(channel.Direct);
        await other.JoinAsync(channel.Direct);

        byte[] Text(uint id) => TestEnvelope.Build(user.Node, id, "Hiking", channel.Hash);
        byte[] ToOne(uint id) => TestEnvelope.Build(user.Node, id, "Hiking", channel.Hash, radioKey.Node);
        AssertPassed(await SendAsync(web, "Hiking", Text(1)));
        AssertPassed(await SendAsync(web, "PKI", Answer(web, radioKey.Node, 2)));
        AssertPassed(await SendAsync(web, "Hiking", ToOne(3)));
        byte[][] before = [Text(1), Answer(web, radioKey.Node, 2), ToOne(3)];
        await AssertReachedAsync(radios, before);

        await stack.StopServicesAsync();
        AssertRefused(RelayProtocol.BroadcastUnchecked, await SendAsync(web, "Hiking", Text(4)));
        AssertRefused(RelayProtocol.BroadcastUnchecked, await SendAsync(web, "PKI", Answer(web, radioKey.Node, 5)));
        AssertRefused(RelayProtocol.BroadcastUnchecked, await SendAsync(web, "Hiking", ToOne(6)));
        await AssertReachedAsync(radios, before);

        var fromRadio = TestEnvelope.Build(radioKey.Node, 7, "Hiking", channel.Hash);
        await radios.Other.Client.PublishBinaryAsync(TestRelay.TopicOf("Hiking"), fromRadio, MqttQualityOfServiceLevel.AtLeastOnce);
        for (var i = 0; i < 250 && !other.Mesh().Any(m => m.Payload.SequenceEqual(fromRadio)); i++) await Task.Delay(20);
        Assert.Contains(other.Mesh(), m => m.Payload.SequenceEqual(fromRadio));

        var toPeer = WebDirect.Topic(WebTopic.Text, peer, user);
        var inChannel = WebDirect.Topic(WebTopic.Text, channel.Direct, user);
        AssertPassed(await web.SendAsync(toPeer));
        AssertPassed(await web.SendAsync(inChannel));
        await other.WaitForWebAsync(2);
        Assert.Equal([toPeer.Topic, inChannel.Topic], other.WebMessages().Select(m => m.Topic));
        byte[][] meanwhile = [.. before, fromRadio];
        await AssertReachedAsync(radios, meanwhile);

        await stack.StartServicesAsync(); // the approvals are saved
        AssertPassed(await SendAsync(web, "Hiking", Text(4)));
        await AssertReachedAsync(radios, [.. meanwhile, Text(4)]);
    }
}
