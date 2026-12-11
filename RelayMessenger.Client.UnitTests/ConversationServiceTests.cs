using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class ConversationServiceTests
{
    private readonly Mock<IMqttService> _mqtt = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly NodeService _nodes = new(NullLogger<NodeService>.Instance);
    private readonly ChannelService _channels;
    private readonly MessageRouterService _router;
    private readonly ConversationService _svc;
    private readonly MeshIdentityService _identityService;
    private readonly MeshChannel _chan = MeshChannel.FromBase64("LongFast", "AQ==");

    public ConversationServiceTests()
    {
        _mqtt.SetupGet(m => m.Region).Returns("US");
        var identity = _identityService = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        _channels = TestChannels.WithLongFast(_storage.Object);
        _router = new MessageRouterService(_mqtt.Object, _nodes, identity, _channels, NullLogger<MessageRouterService>.Instance, new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero));
        _router.InboundSlice = TimeSpan.MaxValue; // handle each raised packet synchronously
        _svc = new ConversationService(_router, _channels, _nodes);
        _router.StartAsync().GetAwaiter().GetResult();
    }

    private void Raise(MeshPublish pub) => _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(pub.Topic, pub.Payload, null!, false)); // no relay time

    private void InboundChannelText(MeshIdentity from, string text)
        => Raise(MeshPacketCodec.BuildChannelPacket("US", from, _chan, MeshPacketCodec.TextData(text)));

    [Fact]
    public void Lists_ConfiguredChannels_EvenWhenEmpty()
    {
        var c = Assert.Single(_svc.GetConversations());
        Assert.Equal("LongFast", c.Title);
        Assert.Null(c.Subtitle);
        Assert.Equal(0, c.UnreadCount);
    }

    [Fact]
    public void ChannelMessage_UpdatesPreviewUnreadAndRaisesChanged()
    {
        var raised = 0;
        _svc.OnChanged += () => raised++;
        var other = MeshPacketCodecTests.NewIdentity();
        InboundChannelText(other, "hi");

        var c = Assert.Single(_svc.GetConversations());
        Assert.Equal($"{other.UserId}: hi", c.Subtitle);
        Assert.Equal(1, c.UnreadCount);
        Assert.Equal(1, _svc.TotalUnread);
        Assert.True(raised > 0);
    }

    [Fact]
    public void MarkRead_ClearsUnread_AndNewMessageCountsAgain()
    {
        var other = MeshPacketCodecTests.NewIdentity();
        InboundChannelText(other, "one");
        var key = ConversationKey.ForChannel("LongFast");
        _svc.MarkRead(key);
        Assert.Equal(0, _svc.TotalUnread);

        Thread.Sleep(5);
        InboundChannelText(other, "two");
        Assert.Equal(1, _svc.TotalUnread);
    }

    [Fact]
    public void SetReadMarker_CountsOlderMessagesAsRead_AndNeverMovesBack()
    {
        var other = MeshPacketCodecTests.NewIdentity();
        var key = ConversationKey.ForChannel("LongFast");
        var old = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.TextData("older"));
        var at = DateTime.UtcNow.AddMinutes(-10);
        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(old.Topic, old.Payload, (DateTime?)at, true));
        Assert.Equal(1, _svc.TotalUnread);

        var raised = 0;
        _svc.OnChanged += () => raised++;
        var joinedAt = new DateTimeOffset(at.AddMinutes(1)).ToUnixTimeMilliseconds();
        _svc.SetReadMarker(key, joinedAt);
        Assert.Equal(0, _svc.TotalUnread);
        Assert.Equal(1, raised);

        // An earlier time later on changes nothing (and a message after the marker still counts).
        _svc.SetReadMarker(key, joinedAt - 60_000);
        Assert.Equal(1, raised);
        var fresh = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.TextData("newer"));
        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(fresh.Topic, fresh.Payload, (DateTime?)at.AddMinutes(5), true));
        Assert.Equal(1, _svc.TotalUnread);
    }

    [Fact]
    public async Task WithAFastDeviceClock_AReplyStillSortsAfterOurMessage_AndCountsAsUnread()
    {
        // This device's clock is 3 minutes fast: the relay's clock is 3 minutes behind ours.
        _mqtt.SetupGet(m => m.RelayClockOffset).Returns(TimeSpan.FromMinutes(-3));
        var key = ConversationKey.ForChannel("LongFast");
        await _router.SendTextAsync("anyone around?");
        _svc.MarkRead(key); // we are looking at the thread when we send

        // The reply comes one minute after ours, by the relay's clock.
        var reply = MeshPacketCodec.BuildChannelPacket("US", MeshPacketCodecTests.NewIdentity(), _chan, MeshPacketCodec.TextData("yes!"));
        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(reply.Topic, reply.Payload, (DateTime?)DateTime.UtcNow.AddMinutes(-2), false));

        Assert.Equal(new[] { "anyone around?", "yes!" }, _router.Messages.Select(m => m.Text));
        Assert.Equal(1, _svc.TotalUnread);
    }

    [Fact]
    public void InboundDirectMessage_CreatesDmThread_WithUnreadAndCanSend()
    {
        var me = _identityService.Current!;
        var other = MeshPacketCodecTests.NewIdentity();
        _nodes.UpdateUser(new MeshUser(other.NodeNum, "Bob", "BOB", other.PublicKey, "", DateTime.UtcNow));
        Raise(MeshPacketCodec.BuildPkiPacket("US", other, me.NodeNum, me.PublicKey, MeshPacketCodec.TextData("psst")));

        var dm = Assert.Single(_svc.GetConversations(), c => c.Key.IsDirect);
        Assert.Equal("Bob", dm.Title);
        Assert.Equal("Bob: psst", dm.Subtitle);
        Assert.Equal(1, dm.UnreadCount);
        Assert.True(dm.CanSend);
        Assert.Single(_svc.GetMessages(ConversationKey.ForDirect(other.NodeNum)));
        _svc.MarkRead(dm.Key);
        Assert.Equal(0, _svc.TotalUnread);
    }

    [Fact]
    public void OpenedThreadWithoutKey_CannotSend()
    {
        var key = ConversationKey.ForDirect(0x1234);
        _svc.EnsureThread(key);
        var dm = Assert.Single(_svc.GetConversations(), c => c.Key.IsDirect);
        Assert.False(dm.CanSend);
    }

    [Fact]
    public void GetMessages_FiltersByConversation()
    {
        var other = MeshPacketCodecTests.NewIdentity();
        InboundChannelText(other, "chan");
        Assert.Single(_svc.GetMessages(ConversationKey.ForChannel("LongFast")));
        Assert.Empty(_svc.GetMessages(ConversationKey.ForChannel("Other")));
        Assert.Empty(_svc.GetMessages(ConversationKey.ForDirect(other.NodeNum)));
    }

    [Fact]
    public void Dispose_Unsubscribes()
    {
        var raised = 0;
        _svc.OnChanged += () => raised++;
        _svc.Dispose();
        InboundChannelText(MeshPacketCodecTests.NewIdentity(), "x");
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task ForgetChannel_DeletesThatChannelsMessages_ButNotOtherThreads()
    {
        await _channels.SaveAsync([new ChannelConfig("LongFast", "AQ=="), new ChannelConfig("Hike", ChannelService.DefaultPsk)]);
        var other = MeshPacketCodecTests.NewIdentity();
        InboundChannelText(other, "on default");
        Raise(MeshPacketCodec.BuildChannelPacket("US", other, MeshChannel.FromBase64("Hike", "AQ=="), MeshPacketCodec.TextData("on hike")));
        var hike = ConversationKey.ForChannel("Hike");
        Assert.Single(_svc.GetMessages(hike));

        await _channels.SaveAsync([new ChannelConfig("LongFast", "AQ==")]); // Hike removed
        var raised = 0;
        _svc.OnChanged += () => raised++;
        var removed = _svc.ForgetChannel("Hike");

        Assert.Equal(1, removed);
        Assert.Empty(_svc.GetMessages(hike));
        Assert.Single(_svc.GetMessages(ConversationKey.ForChannel("LongFast")));
        Assert.True(raised > 0);
    }

    [Fact]
    public void ForgetChannel_KeepsMessages_WhileAChannelStillUsesTheName()
    {
        InboundChannelText(MeshPacketCodecTests.NewIdentity(), "keep me");

        Assert.Equal(0, _svc.ForgetChannel("LongFast"));
        Assert.Single(_svc.GetMessages(ConversationKey.ForChannel("LongFast")));
    }
}
