using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// The events a notification service closes its notifications by: <see cref="ConversationService.ConversationRead"/>,
/// <see cref="ConversationService.ConversationRemoved"/> and <see cref="ConversationService.AllRemoved"/>.
/// </summary>
public class ConversationEventsTests
{
    private readonly Mock<IMqttService> _mqtt = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly NodeService _nodes = new(NullLogger<NodeService>.Instance);
    private readonly ChannelService _channels;
    private readonly MessageRouterService _router;
    private readonly ConversationService _svc;
    private readonly MeshChannel _chan = MeshChannel.FromBase64("LongFast", "AQ==");

    public ConversationEventsTests()
    {
        _mqtt.SetupGet(m => m.Region).Returns("US");
        var identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        _channels = TestChannels.WithLongFast(_storage.Object);
        _router = new MessageRouterService(_mqtt.Object, _nodes, identity, _channels, NullLogger<MessageRouterService>.Instance, new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero));
        _router.InboundSlice = TimeSpan.MaxValue; // handle each raised packet synchronously
        _svc = new ConversationService(_router, _channels, _nodes);
        _router.StartAsync().GetAwaiter().GetResult();
    }

    private void Raise(MeshPublish pub) => _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(pub.Topic, pub.Payload, null!, false));

    private void ChannelText(MeshIdentity from, string text, MeshChannel? chan = null)
        => Raise(MeshPacketCodec.BuildChannelPacket("US", from, chan ?? _chan, MeshPacketCodec.TextData(text)));

    private static readonly ConversationKey LongFast = ConversationKey.ForChannel("LongFast");

    [Fact]
    public void MarkRead_RaisesConversationRead_EveryTime_EvenWhenNothingMoved()
    {
        var read = new List<ConversationKey>();
        _svc.ConversationRead += read.Add;
        ChannelText(MeshPacketCodecTests.NewIdentity(), "one");

        _svc.MarkRead(LongFast); // moves the marker
        _svc.MarkRead(LongFast); // nothing new: a notification for an open thread still has to close
        _svc.MarkRead(ConversationKey.ForDirect(42)); // an empty thread

        Assert.Equal([LongFast, LongFast, ConversationKey.ForDirect(42)], read);
    }

    [Fact]
    public void ConversationRead_IsRaisedAfterTheUnreadCountDropped()
    {
        ChannelText(MeshPacketCodecTests.NewIdentity(), "one");
        var unreadWhenRaised = -1;
        _svc.ConversationRead += _ => unreadWhenRaised = _svc.TotalUnread;

        _svc.MarkRead(LongFast);

        Assert.Equal(0, unreadWhenRaised);
    }

    [Fact]
    public void DeleteConversations_RaisesConversationRemoved_ForEachKey_AfterTheyAreGone()
    {
        var other = MeshPacketCodecTests.NewIdentity();
        ChannelText(other, "one");
        var dm = ConversationKey.ForDirect(other.NodeNum);
        var removed = new List<ConversationKey>();
        var leftWhenRaised = -1;
        _svc.ConversationRemoved += k => { removed.Add(k); leftWhenRaised = _svc.GetMessages(LongFast).Count; };

        _svc.DeleteConversations([LongFast, dm]);

        Assert.Equal(2, removed.Count);
        Assert.Contains(LongFast, removed);
        Assert.Contains(dm, removed);
        Assert.Equal(0, leftWhenRaised);
    }

    [Fact]
    public void DeleteConversations_WithNoKeys_RaisesNothing()
    {
        var raised = 0;
        _svc.ConversationRemoved += _ => raised++;

        _svc.DeleteConversations([]);

        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task ForgetChannel_RaisesConversationRemoved_WhenItForgets()
    {
        await _channels.SaveAsync([new ChannelConfig("LongFast", "AQ=="), new ChannelConfig("Hike", ChannelService.DefaultPsk)]);
        ChannelText(MeshPacketCodecTests.NewIdentity(), "on hike", MeshChannel.FromBase64("Hike", "AQ=="));
        await _channels.SaveAsync([new ChannelConfig("LongFast", "AQ==")]); // Hike removed
        var removed = new List<ConversationKey>();
        _svc.ConversationRemoved += removed.Add;

        _svc.ForgetChannel("Hike");

        Assert.Equal([ConversationKey.ForChannel("Hike")], removed);
    }

    [Fact]
    public void ForgetChannel_RaisesNothing_WhileAChannelStillUsesTheName()
    {
        var raised = 0;
        _svc.ConversationRemoved += _ => raised++;

        Assert.Equal(0, _svc.ForgetChannel("LongFast"));

        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task DeleteAllAsync_RaisesAllRemoved_Once_AfterEverythingIsGone()
    {
        ChannelText(MeshPacketCodecTests.NewIdentity(), "one");
        var raised = 0;
        var leftWhenRaised = -1;
        _svc.AllRemoved += () => { raised++; leftWhenRaised = _router.Messages.Count; };
        var perKey = 0;
        _svc.ConversationRemoved += _ => perKey++;

        await _svc.DeleteAllAsync();

        Assert.Equal(1, raised);
        Assert.Equal(0, leftWhenRaised);
        Assert.Equal(0, perKey); // one event for all of them
    }

    [Fact]
    public void DeletingSingleMessages_RaisesNoRemovalEvent()
    {
        ChannelText(MeshPacketCodecTests.NewIdentity(), "one");
        var raised = 0;
        _svc.ConversationRemoved += _ => raised++;
        _svc.AllRemoved += () => raised++;

        _svc.DeleteMessages(_router.Messages);

        Assert.Equal(0, raised);
    }
}
