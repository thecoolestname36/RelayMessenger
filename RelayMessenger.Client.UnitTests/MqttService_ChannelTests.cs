using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MQTTnet;
using MQTTnet.Packets;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// Direct channels on the connection (docs/conversation-modes-plan.md §5.1, §5.4): which are subscribed, with what proof, when one can be
/// written to; and the gate in front of <c>msh/</c> as the last thing before a packet leaves.
/// </summary>
public class MqttService_ChannelTests : IAsyncDisposable
{
    private static readonly string Psk = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());

    private readonly MeshIdentityService _identity = MqttServiceTestKit.Identity();
    private readonly ChannelService _channels = TestChannels.WithLongFast(new Mock<IStorageInterop>().Object);
    private readonly List<MqttClientSubscribeOptions> _subscribes = new();
    private readonly List<string> _unsubscribed = new();
    private readonly List<string> _published = new();
    private readonly FakeApprovals _approvals = new();
    private MqttClientPublishResult _answer = new(1, MqttClientPublishReasonCode.Success, null, []); // the relay's PUBACK
    private readonly MqttService _service;
    private bool _connected;
    private string? _limit = "50";
    private string _webDm = "1";
    private string? _asks; // the relay's broadcast-approval
    private Task _suback = Task.CompletedTask;
    private Task _everySuback = Task.CompletedTask;

    public MqttService_ChannelTests()
    {
        _service = MqttServiceTestKit.Service(Create, _identity, _channels, _approvals);
        _service.MinReconnectDelay = _service.MaxReconnectDelay = TimeSpan.FromMilliseconds(5);
    }

    public ValueTask DisposeAsync() => _service.DisposeAsync();

    private IMqttClient Create()
    {
        var client = new Mock<IMqttClient>();
        client.SetupGet(c => c.IsConnected).Returns(() => _connected);
        client.Setup(c => c.ConnectAsync(It.IsAny<MqttClientOptions>(), It.IsAny<CancellationToken>())).Returns(() =>
        {
            _connected = true;
            var props = new List<MqttUserProperty> { Prop(RelayProtocol.WebDmProperty, _webDm) };
            if (_limit is not null) props.Add(Prop(RelayProtocol.WebChannelsProperty, _limit));
            if (_asks is not null) props.Add(Prop(RelayProtocol.BroadcastApprovalProperty, _asks));
            return Task.FromResult(new MqttClientConnectResult { UserProperties = props });
        });
        client.Setup(c => c.SubscribeAsync(It.IsAny<MqttClientSubscribeOptions>(), It.IsAny<CancellationToken>())).Returns(async (MqttClientSubscribeOptions o, CancellationToken _) =>
        {
            lock (_subscribes) _subscribes.Add(o);
            await _everySuback;
            if (o.UserProperties is { Count: > 0 }) await _suback;
            return null!;
        });
        client.Setup(c => c.UnsubscribeAsync(It.IsAny<MqttClientUnsubscribeOptions>(), It.IsAny<CancellationToken>()))
            .Returns((MqttClientUnsubscribeOptions o, CancellationToken _) => { lock (_subscribes) _unsubscribed.AddRange(o.TopicFilters); return Task.FromResult<MqttClientUnsubscribeResult>(null!); });
        client.Setup(c => c.DisconnectAsync(It.IsAny<MqttClientDisconnectOptions>(), It.IsAny<CancellationToken>())).Callback(() => _connected = false).Returns(Task.CompletedTask);
        client.Setup(c => c.PublishAsync(It.IsAny<MqttApplicationMessage>(), It.IsAny<CancellationToken>()))
            .Callback<MqttApplicationMessage, CancellationToken>((m, _) => { lock (_published) _published.Add(m.Topic); })
            .ReturnsAsync(() => _answer);
        client.Setup(c => c.Dispose()).Callback(() => _connected = false);
        return client.Object;
    }

    private static MqttUserProperty Prop(string name, string value) => new(name, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(value));

    [Fact]
    public async Task WhetherBroadcastNeedsAnApproval_IsWhatTheLastConnackSaid()
    {
        Assert.False(_service.BroadcastNeedsApproval);
        Assert.True(_service.RelayUnknown); // nobody has said so yet
        _asks = "1";
        await _service.ConnectAsync();
        Assert.True(_service.BroadcastNeedsApproval);
        Assert.False(_service.RelayUnknown);
        _connected = false; // the link is gone
        Assert.False(_service.RelayUnknown);
        Assert.True(_service.BroadcastNeedsApproval); // a relay that asks goes on asking while we are away
        _asks = null;
        await _service.ConnectAsync();
        Assert.False(_service.BroadcastNeedsApproval); // a relay alone says nothing of it
    }

    /// <summary>One after the other, each subscription would cost a round trip before "connected".</summary>
    [Fact]
    public async Task AConnect_AsksForAllItsSubscriptionsAtOnce_AndIsConnectedOnlyWithTheLastAnswer()
    {
        var answers = new TaskCompletionSource();
        _everySuback = answers.Task;
        await _service.SubscribeAsync("msh/US/2/e/#");
        var key = (await _identity.GetAsync()).PublicKey;

        var connect = _service.ConnectAsync();

        for (var i = 0; i < 300 && AskedFor().Count < 4; i++) await Task.Delay(10);
        Assert.Equal(["msh/US/2/e/#", WebTopic.ToMeFilter(key), WebTopic.FromMeFilter(key), WebTopic.ChannelFilter(IdOf(_channels.Find("LongFast")!))], AskedFor());
        Assert.False(_service.IsConnected);
        answers.SetResult();
        await connect;
        Assert.True(_service.IsConnected);

        List<string> AskedFor() { lock (_subscribes) return _subscribes.SelectMany(s => s.TopicFilters).Select(f => f.Topic).ToList(); }
    }

    private static string IdOf(ChannelConfig c) => DirectChannelKeys.Derive(c.Name, MeshCrypto.ExpandPsk(c.Psk)).ChannelId;
    private WebChannelStatus StatusOf(string name) => _service.ChannelStatus(IdOf(_channels.Find(name)!));

    /// <summary>The SUBSCRIBE packets that asked for channels.</summary>
    private List<MqttClientSubscribeOptions> ForChannels() { lock (_subscribes) return _subscribes.Where(s => s.UserProperties is { Count: > 0 }).ToList(); }

    private async Task<string> TextTopicAsync(string channel) => WebTopic.ForChannel(WebTopic.Text, IdOf(_channels.Find(channel)!), (await _identity.GetAsync()).PublicKey).Topic;

    private static Task Eventually(Func<bool> condition) => DirectPeer.UntilAsync(condition);

    private async Task SaveAsync(int count)
    {
        await _channels.EnsureLoadedAsync(); // or the connect loads the default one
        await _channels.SaveAsync(Enumerable.Range(0, count).Select(i => new ChannelConfig($"C{i}", Psk)));
    }

    [Fact]
    public async Task EveryChannel_IsSubscribedInOnePacket_WithItsCertificateForTheProvenKey_BeforeConnectedIsSaid()
    {
        await SaveAsync(50);
        var atAnnounce = -1;
        _service.OnConnectionStatusChanged += up => { if (up) atAnnounce = ForChannels().Count; };
        await _service.ConnectAsync();

        Assert.Equal(1, atAnnounce);
        var packet = Assert.Single(ForChannels());
        Assert.Equal(50, packet.TopicFilters.Count);
        Assert.Equal(_channels.Configs.Select(c => WebTopic.ChannelFilter(IdOf(c))), packet.TopicFilters.Select(f => f.Topic));
        Assert.All(packet.TopicFilters, f => Assert.True(f.NoLocal)); // our own texts do not come back to this device
        var me = _identity.Current!.PublicKey;
        Assert.All(packet.UserProperties, p => Assert.Equal(RelayProtocol.MemberProofProperty, p.Name));
        var proven = packet.UserProperties.Select(p =>
        {
            Assert.True(DirectChannel.TryParseMemberProof(p.ReadValueAsString(), out var channel, out var certificate));
            Assert.True(DirectChannel.VerifyMember(channel, me, certificate));
            return channel;
        });
        Assert.Equal(_channels.Configs.Select(IdOf), proven);
        Assert.True(packet.UserProperties.Sum(p => p.Name.Length + p.ReadValueAsString().Length + 5) + packet.TopicFilters.Sum(f => f.Topic.Length + 3) < 32 * 1024);
        Assert.All(_channels.Configs, c => Assert.Equal(WebChannelStatus.Ready, StatusOf(c.Name)));
    }

    [Fact]
    public async Task MoreChannelsThanTheRelayAllows_AreNeverAskedFor_AndSaySo_UntilThereIsRoom()
    {
        _limit = "3";
        await SaveAsync(5);
        await _service.ConnectAsync();

        Assert.Equal(3, ForChannels().Sum(s => s.TopicFilters.Count));
        Assert.Equal([WebChannelStatus.Ready, WebChannelStatus.Ready, WebChannelStatus.Ready, WebChannelStatus.OverLimit, WebChannelStatus.OverLimit], _channels.Configs.Select(c => StatusOf(c.Name)));
        Assert.NotNull(ChannelSendingText.DirectProblem(StatusOf("C3")));
        var topic = await TextTopicAsync("C3");
        await Assert.ThrowsAsync<ArgumentException>(() => _service.PublishWebAsync(topic, [1])); // given up at once, not tried again and again

        await _channels.SaveAsync(_channels.Configs.Where(c => c.Name != "C0"));
        await Eventually(() => StatusOf("C3") == WebChannelStatus.Ready);
        Assert.Equal(WebChannelStatus.OverLimit, StatusOf("C4"));
        await _service.PublishWebAsync(topic, [1]);
        Assert.Equal([topic], _published);
    }

    [Fact]
    public async Task ManyChannels_GoInAsFewPacketsAsFit()
    {
        _limit = "250";
        await SaveAsync(250);
        await _service.ConnectAsync();
        Assert.Equal([100, 100, 50], ForChannels().Select(s => s.TopicFilters.Count));
        Assert.All(ForChannels(), s => Assert.Equal(s.TopicFilters.Count, s.UserProperties.Count));
    }

    /// <summary>The relay did not say how many it takes: one too many would end the connection, so none is asked for.</summary>
    [Fact]
    public async Task ARelayThatDoesNotSayHowMany_IsAskedForNone()
    {
        _limit = null;
        await _service.ConnectAsync();
        Assert.Empty(ForChannels());
        Assert.Equal(WebDmStatus.Ready, _service.WebDm);
    }

    [Fact]
    public async Task WithoutAProvenKey_NoChannelIsAskedFor()
    {
        _webDm = "0";
        for (var i = 0; i < MqttService.MaxUnprovenRetries; i++) await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ConnectAsync());
        await Eventually(() => _service.IsConnected);
        Assert.Empty(ForChannels());
        Assert.Equal(WebChannelStatus.Unproven, StatusOf("LongFast"));
        Assert.Equal(DeliveryRow.UnprovenText, ChannelSendingText.DirectProblem(StatusOf("LongFast")));
    }

    [Fact]
    public async Task AChannelThatComesOrGoes_IsSubscribedOrLeft_AndTheOthersAreNotAskedForAgain()
    {
        await _service.ConnectAsync();
        var raised = 0;
        _service.OnChannelStatusChanged += () => Interlocked.Increment(ref raised);
        await _channels.JoinAsync([new ChannelConfig("Ridge", Psk)]);
        await Eventually(() => StatusOf("Ridge") == WebChannelStatus.Ready && raised > 0);

        Assert.Equal([WebTopic.ChannelFilter(IdOf(_channels.Find("Ridge")!))], ForChannels()[^1].TopicFilters.Select(f => f.Topic));
        var longFast = _channels.Find("LongFast")!;
        await _channels.SaveAsync([_channels.Find("Ridge")!]);
        await Eventually(() => { lock (_subscribes) return _unsubscribed.Count > 0; });
        Assert.Equal([WebTopic.ChannelFilter(IdOf(longFast))], _unsubscribed);
        Assert.Equal(2, ForChannels().Count);

        await _channels.SetModeAsync("Ridge", DeliveryMode.Broadcast); // how the user sends changes nothing about what they hear
        await _channels.SetNumberAsync("Ridge", 1);
        Assert.Equal(2, ForChannels().Count);
        Assert.Equal(WebChannelStatus.Ready, StatusOf("Ridge"));
    }

    [Fact]
    public async Task AChannel_CanBeWrittenToOnceItsSubackIsIn()
    {
        await _service.ConnectAsync();
        var suback = new TaskCompletionSource();
        _suback = suback.Task;
        await _channels.JoinAsync([new ChannelConfig("Ridge", Psk)]);
        Assert.Equal(WebChannelStatus.Waiting, StatusOf("Ridge"));

        var publish = _service.PublishWebAsync(await TextTopicAsync("Ridge"), [1]);
        Assert.False(publish.IsCompleted);
        Assert.Empty(_published);

        suback.SetResult();
        await publish;
        Assert.Single(_published);
        Assert.Equal(WebChannelStatus.Ready, StatusOf("Ridge"));
    }

    [Fact]
    public async Task AChannelWeDoNotHave_CannotBeWrittenTo()
    {
        await _service.ConnectAsync();
        var gone = WebTopic.ForChannel(WebTopic.Text, IdOf(new ChannelConfig("Gone", Psk)), (await _identity.GetAsync()).PublicKey).Topic;
        await Assert.ThrowsAsync<ArgumentException>(() => _service.PublishWebAsync(gone, [1]));
        Assert.Empty(_published);
    }

    /// <summary>The relay closes a connection that shows a certificate for another key than the one it proved.</summary>
    [Fact]
    public async Task ANewIdentity_ShowsItsOwnCertificates_NeverTheOldOnes()
    {
        await _service.ConnectAsync();
        var before = _identity.Current!.PublicKey;
        await _identity.RegenerateAsync();
        await Eventually(() => ForChannels().Count == 2 && _service.IsConnected);

        byte[][] keys = [before, _identity.Current!.PublicKey];
        for (var i = 0; i < 2; i++)
        {
            Assert.True(DirectChannel.TryParseMemberProof(ForChannels()[i].UserProperties[0].ReadValueAsString(), out var channel, out var certificate));
            Assert.True(DirectChannel.VerifyMember(channel, keys[i], certificate));
            Assert.False(DirectChannel.VerifyMember(channel, keys[1 - i], certificate));
        }
    }

    // ---- The gate in front of msh/ ----

    [Fact]
    public async Task TheGate_IsAskedLast_SoAPacketThatWaitedIsNotSent_OnceTheChannelIsDirect()
    {
        _channels.OnBroadcast();
        await _service.ConnectAsync();
        await _service.PublishTextAsync();
        await _service.PublishTextAsync(); // the burst is used up: the next one waits for its turn
        var waiting = _service.PublishTextAsync();
        Assert.False(waiting.IsCompleted);

        await _channels.SetModeAsync("LongFast", DeliveryMode.Direct);

        await Assert.ThrowsAsync<ArgumentException>(() => waiting);
        await Assert.ThrowsAsync<ArgumentException>(() => _service.PublishTextAsync());
        Assert.Equal(2, _published.Count);
    }

    [Fact]
    public async Task ATextThatWaitedForTheConnection_IsNotSent_OnceTheChannelIsDirect_AndShowsAsFailed()
    {
        _channels.OnBroadcast();
        var queue = new OutboundQueue(_service, interval: TimeSpan.Zero);
        var router = new MessageRouterService(_service, new NodeService(NullLogger<NodeService>.Instance), _identity, _channels, NullLogger<MessageRouterService>.Instance, queue) { InboundSlice = TimeSpan.MaxValue };
        await router.SendTextAsync("written offline", "LongFast");
        await _channels.SetModeAsync("LongFast", DeliveryMode.Direct);

        await _service.ConnectAsync();
        await Eventually(() => queue.Count == 0);

        Assert.Empty(_published);
        var text = Assert.Single(router.Messages);
        Assert.True(router.IsFailed(text));

        // Resend sends it the way the user has chosen now.
        await router.ResendAsync(text);
        await Eventually(() => queue.Count == 0);
        Assert.Equal([await TextTopicAsync("LongFast")], _published);
    }

    /// <summary>What the relay says in the PUBACK. Only a refusal that names one of the two reasons is one a text may go Direct for.</summary>
    [Theory]
    [InlineData(RelayProtocol.BroadcastRefusalProperty, RelayProtocol.BroadcastNotApproved, BroadcastRefusal.NotApproved)]
    [InlineData(RelayProtocol.BroadcastRefusalProperty, RelayProtocol.BroadcastUnchecked, BroadcastRefusal.Unchecked)]
    [InlineData(RelayProtocol.BroadcastRefusalProperty, "something new", null)]
    [InlineData("other", RelayProtocol.BroadcastNotApproved, null)]
    [InlineData(null, null, null)] // one of today's refusals
    public async Task ARefusedBroadcast_IsAFailureOfItsOwn_WithTheRelaysReason(string? property, string? value, BroadcastRefusal? reason)
    {
        _channels.OnBroadcast();
        await _service.ConnectAsync();
        _answer = new MqttClientPublishResult(1, MqttClientPublishReasonCode.NotAuthorized, null, property is null ? [] : [Prop(property, value!)]);

        var ex = await Record.ExceptionAsync(() => _service.PublishTextAsync());

        if (reason is null) Assert.IsType<ArgumentException>(ex);
        else Assert.Equal((reason, true), (Assert.IsType<BroadcastRefusedException>(ex).Reason, ((BroadcastRefusedException)ex).ByRelay));
    }

    /// <summary>On a relay that asks, the app's own lock lets nothing out that no admin has approved, also what was approved when it was queued.</summary>
    [Fact]
    public async Task TheGate_HoldsBackWhatIsNotApproved_OnARelayThatAsks_AlsoWhatWaited()
    {
        _asks = "1";
        _channels.OnBroadcast();
        await _service.ConnectAsync();
        Assert.False((await Assert.ThrowsAsync<BroadcastRefusedException>(() => _service.PublishTextAsync())).ByRelay);
        Assert.Empty(_published);

        _approvals.Set("LongFast", ApprovalState.Approved, 0);
        await _service.PublishTextAsync();
        await _service.PublishTextAsync(); // the burst is used up: the next one waits for its turn
        var waiting = _service.PublishTextAsync();
        Assert.False(waiting.IsCompleted);
        _approvals.Set("LongFast", ApprovalState.Denied);
        Assert.Equal(BroadcastRefusal.NotApproved, (await Assert.ThrowsAsync<BroadcastRefusedException>(() => waiting)).Reason);
        Assert.Equal(2, _published.Count);
    }

    /// <summary>A message sealed for one person passes by its conversation: its mode on this device and, on such a relay, its approval.</summary>
    [Fact]
    public async Task TheGate_JudgesASealedMessage_ByItsConversation()
    {
        _asks = "1";
        await _service.ConnectAsync();
        var you = TestIds.Identity(2);
        var ack = MeshPacketCodec.BuildPkiPacket("US", TestIds.Identity(1), you.NodeNum, you.PublicKey, MeshPacketCodec.AckData(5));
        await Assert.ThrowsAsync<BroadcastRefusedException>(() => _service.PublishAsync(ack.Topic, ack.Payload, ack.Headers));
        _approvals.Set(ConversationKey.ForDirect(TestIds.Identity(3).NodeNum), ApprovalState.Approved); // somebody else's conversation
        await Assert.ThrowsAsync<BroadcastRefusedException>(() => _service.PublishAsync(ack.Topic, ack.Payload, ack.Headers));
        _approvals.Set(ConversationKey.ForDirect(you.NodeNum), ApprovalState.Approved);
        await _service.PublishAsync(ack.Topic, ack.Payload, ack.Headers);
        Assert.Single(_published);
    }
}
