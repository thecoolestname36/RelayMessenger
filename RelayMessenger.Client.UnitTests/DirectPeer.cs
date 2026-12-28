using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// A relay for tests: hands a <c>web/</c> publish to every connected peer whose key is the topic's <c>to</c> or <c>from</c> (as the
/// real one does, the sender's other devices and the sender itself included), one in a Direct channel to every other connected peer that
/// has the channel, and an <c>msh/</c> publish to every other peer as a <c>web-proven</c> packet. Relay times only go up.
/// </summary>
internal sealed class FakeRelay
{
    private long _clock = DateTimeOffset.UtcNow.AddMinutes(-30).ToUnixTimeMilliseconds();
    public List<DirectPeer> Peers { get; } = new();

    public long Next() => Interlocked.Increment(ref _clock);

    /// <summary>The relay's time now, Unix ms (what <see cref="Next"/> would be, without moving it).</summary>
    public long Now => Interlocked.Read(ref _clock);

    public void RouteWeb(DirectPeer from, string topic, byte[] payload)
    {
        if (!WebTopic.TryParse(topic, out var t)) return;
        var at = DateTimeOffset.FromUnixTimeMilliseconds(Next()).UtcDateTime;
        foreach (var peer in Peers.ToArray())
        {
            if (!peer.Online) continue;
            var key = peer.Me.PublicKey;
            if (t.IsMessage ? key.AsSpan().SequenceEqual(t.AddressKey) || key.AsSpan().SequenceEqual(t.FromKey)
                : peer != from && peer.Channels.Channels.Any(c => DirectChannelKeys.Derive(c.Name, c.Key).ChannelId == t.Address))
                peer.Mqtt.Raise(m => m.WebMessageReceived += null, new WebDelivery(topic, payload, at));
        }
    }

    public void RouteMesh(DirectPeer from, string topic, byte[] payload)
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(Next()).UtcDateTime;
        foreach (var peer in Peers.ToArray())
            if (peer != from && peer.Online)
                peer.Mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(topic, payload, at, false, from.Me.PublicKey));
    }
}

/// <summary>
/// What a peer published. The outbound queue adds from its own thread while the test reads, so every access takes the lock and
/// enumerating goes over a copy.
/// </summary>
internal sealed class PublishLog : IReadOnlyList<(string Topic, byte[] Payload)>
{
    private readonly List<(string Topic, byte[] Payload)> _items = new();
    public void Add((string Topic, byte[] Payload) item) { lock (_items) _items.Add(item); }
    public void Clear() { lock (_items) _items.Clear(); }
    public int Count { get { lock (_items) return _items.Count; } }
    public (string Topic, byte[] Payload) this[int index] { get { lock (_items) return _items[index]; } }
    public (string Topic, byte[] Payload)[] ToArray() { lock (_items) return _items.ToArray(); }
    public IEnumerator<(string Topic, byte[] Payload)> GetEnumerator() => ((IEnumerable<(string Topic, byte[] Payload)>)ToArray()).GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>One web app on a <see cref="FakeRelay"/>: the router, its archive and conversation list, and what it published.</summary>
internal sealed class DirectPeer
{
    private readonly FakeRelay _relay;
    private readonly TimeSpan _interval;
    private readonly bool _announced;
    private readonly Dictionary<string, string> _storage = new();
    public readonly FakeMessageStore Store = new();
    public readonly PublishLog WebPublished = new();
    public readonly PublishLog MeshPublished = new();
    /// <summary>The headers of what went on <c>web/</c> with any.</summary>
    public readonly List<IReadOnlyDictionary<string, string>> WebHeaders = new();
    /// <summary>The same publishes with the app headers each carried.</summary>
    public readonly List<(string Topic, byte[] Payload, IReadOnlyDictionary<string, string> Headers)> MeshSent = new();
    /// <summary>What the app asked to publish on <c>msh/</c> and its own gate held back (the real <see cref="MeshGate"/>): the router asks for none of it.</summary>
    public readonly PublishLog HeldBack = new();
    /// <summary>This relay has Relay Services registered: Broadcast needs an approval (<see cref="Approvals"/>).</summary>
    public bool NeedsApproval;
    /// <summary>What Relay Services has told this app; it survives a reload, as the real one's last answers do.</summary>
    public readonly FakeApprovals Approvals = new();
    /// <summary>The relay refuses what this app sends on <c>msh/</c>, with this reason; <see cref="BroadcastRefusal.None"/> passes it on.</summary>
    public BroadcastRefusal Refuses;
    public bool Online = true;
    public WebDmStatus WebDm = WebDmStatus.Ready;
    /// <summary>Reads from this device's storage wait a turn, as the browser's do (the first send after a page load reads some).</summary>
    public bool YieldingStorage;

    public Mock<IMqttService> Mqtt { get; private set; } = null!;
    public NodeService Nodes { get; private set; } = null!;
    public MeshIdentityService Identity { get; private set; } = null!;
    public MessageArchive Archive { get; private set; } = null!;
    public DeliveryModeService Delivery { get; private set; } = null!;
    public MessageRouterService Router { get; private set; } = null!;
    public ConversationService Conversations { get; private set; } = null!;
    /// <summary>The conversation list as saved for the next start.</summary>
    public SavedList List { get; private set; } = null!;
    /// <summary>The libraries the connection needs, fetched after the first screen.</summary>
    public readonly Mock<ILaterLibraries> Libraries = new();
    public IReadOnlyDictionary<string, string> Storage => _storage;
    public OutboundQueue Queue { get; private set; } = null!;
    public ChannelService Channels { get; private set; } = null!;
    /// <summary>The browser's fix, for what the app answers from it; none until a test sets one.</summary>
    public OwnLocation Location { get; private set; } = null!;
    public MeshIdentity Me => Identity.Current!;

    private DirectPeer(FakeRelay relay, string name, TimeSpan interval, bool announced)
    {
        _relay = relay;
        _interval = interval;
        _announced = announced;
        Name = name;
    }

    public string Name { get; }

    /// <param name="announced">Our NodeInfo has gone out in LongFast already, so nothing goes ahead of the first thing we send there.</param>
    public static async Task<DirectPeer> StartAsync(FakeRelay relay, string name, string? privateKeyBase64 = null, TimeSpan? interval = null, bool announced = true, bool needsApproval = false)
    {
        var peer = new DirectPeer(relay, name, interval ?? TimeSpan.Zero, announced) { NeedsApproval = needsApproval };
        await peer.BuildAsync(privateKeyBase64);
        relay.Peers.Add(peer);
        return peer;
    }

    /// <summary>The page is loaded again: everything this device saved is read back, nothing else survives.</summary>
    public async Task ReloadAsync(bool start = true)
    {
        await Archive.FlushAsync();
        await Nodes.SaveNowAsync();
        var key = Convert.ToBase64String(Me.PrivateKey);
        await BuildAsync(key, start);
    }

    private async Task BuildAsync(string? privateKeyBase64, bool start = true)
    {
        var storage = new Mock<IStorageInterop>();
        storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).Returns(async (string k) =>
        {
            if (YieldingStorage) await Task.Yield();
            return _storage.GetValueOrDefault(k);
        });
        storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { _storage[k] = v; return Task.CompletedTask; });
        Identity = new MeshIdentityService(storage.Object, NullLogger<MeshIdentityService>.Instance);
        if (privateKeyBase64 is not null) await Identity.ImportPrivateKeyAsync(privateKeyBase64);
        await Identity.GetAsync();
        await Identity.UpdateNamesAsync(Name, Name[..Math.Min(4, Name.Length)]);
        if (_announced && !_storage.ContainsKey("mesh_channel_names"))
        {
            await Identity.MarkParticipatingAsync();
            await Identity.SetChannelNamesAsync(new Dictionary<string, string>
            {
                [MessageRouterService.ChannelId(MeshChannel.FromBase64("LongFast", ChannelService.DefaultPsk))] = MessageRouterService.NamesOf(Me),
            });
        }

        Mqtt = new Mock<IMqttService>();
        Mqtt.SetupGet(m => m.Region).Returns("US");
        Mqtt.SetupGet(m => m.IsConnected).Returns(true);
        Mqtt.SetupGet(m => m.WebDm).Returns(() => WebDm);
        Mqtt.SetupGet(m => m.BroadcastNeedsApproval).Returns(() => NeedsApproval);
        Mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns((string topic, byte[] payload, CancellationToken _) => { WebPublished.Add((topic, payload)); _relay.RouteWeb(this, topic, payload); return Task.CompletedTask; });
        Mqtt.Setup(m => m.PublishWebAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns((string topic, byte[] payload, IReadOnlyDictionary<string, string> headers, CancellationToken ct) => { WebHeaders.Add(headers); return Mqtt.Object.PublishWebAsync(topic, payload, ct); });
        Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns((string topic, byte[] payload, IReadOnlyDictionary<string, string> headers, CancellationToken _) => PublishMesh(topic, payload, headers));

        Nodes = new NodeService(NullLogger<NodeService>.Instance, storage.Object, new JsonRows(storage.Object));
        var channels = Channels = TestChannels.WithLongFast(storage.Object);
        if (!_storage.ContainsKey("mesh_channels")) channels.OnBroadcast(); // the first page load; later ones read what was saved
        Archive = new MessageArchive(Store, storage.Object) { WriteDelay = TimeSpan.FromMilliseconds(1) };
        Delivery = new DeliveryModeService(Nodes, storage.Object, Identity);
        Queue = new OutboundQueue(Mqtt.Object, interval: _interval);
        _gate = new MeshGate(Identity, channels, new BroadcastRule(channels, Delivery, () => Approvals));
        Router = new MessageRouterService(Mqtt.Object, Nodes, Identity, channels, NullLogger<MessageRouterService>.Instance, Queue, Archive,
            Location = new OwnLocation(), storage.Object, new FakeRelayServices { IsAvailable = NeedsApproval }, Delivery, approvals: Approvals, list: List = new SavedList(storage.Object, new JsonRows(storage.Object)), libraries: Libraries.Object)
            { InboundSlice = TimeSpan.MaxValue, AskRadioDelay = () => TimeSpan.Zero };
        Conversations = new ConversationService(Router, channels, Nodes, Archive, List);
        if (start) await Router.StartAsync();
    }

    private MeshGate _gate = null!;

    /// <summary>As the MQTT service publishes: the gate first, then the relay's answer.</summary>
    public Task PublishMesh(string topic, byte[] payload, IReadOnlyDictionary<string, string> headers)
    {
        if (_gate.Check(topic, payload, NeedsApproval) is var pass and not MeshPass.Allowed)
        {
            HeldBack.Add((topic, payload));
            return Task.FromException(pass == MeshPass.NotApproved ? new BroadcastRefusedException(BroadcastRefusal.NotApproved, byRelay: false) : new ArgumentException("Not sent"));
        }
        if (Refuses != BroadcastRefusal.None) return Task.FromException(new BroadcastRefusedException(Refuses, byRelay: true));
        lock (MeshSent) MeshSent.Add((topic, payload, headers));
        MeshPublished.Add((topic, payload));
        _relay.RouteMesh(this, topic, payload);
        return Task.CompletedTask;
    }

    /// <summary>
    /// This device has the other's key and names on record and has heard them in LongFast; <paramref name="seen"/> also marks them as seen
    /// on the web app now.
    /// </summary>
    public void Know(DirectPeer other, bool seen = true)
    {
        Nodes.RecordContact(other.Me.NodeNum, other.Me.PublicKey, other.Me.LongName, other.Me.ShortName, _relay.Next());
        Nodes.NoteHeardOn(other.Me.NodeNum, "LongFast", DateTime.UtcNow);
        if (seen) Nodes.NoteSeenOnWeb(other.Me.NodeNum, other.Me.PublicKey, _relay.Next());
    }

    /// <summary>The user has a conversation with them (opened it), so their texts are no request.</summary>
    public void OpenThread(DirectPeer other) => Router.OpenThread(other.Me.NodeNum);

    public IReadOnlyList<ChatMessage> Thread(DirectPeer other) => Router.MessagesIn(ConversationKey.ForDirect(other.Me.NodeNum));

    public IReadOnlyList<ChatMessage> Channel(string name = "LongFast") => Router.MessagesIn(ConversationKey.ForChannel(name));

    public IReadOnlyList<ChatMessage> Thread(MeshIdentity other) => Router.MessagesIn(ConversationKey.ForDirect(other.NodeNum));

    /// <summary>What this device published on <c>web/</c> of this kind, opened with our key.</summary>
    public List<(WebTopic Topic, uint Id, byte[] Content)> Sent(string kind)
    {
        var result = new List<(WebTopic, uint, byte[])>();
        foreach (var (topic, payload) in WebPublished)
        {
            if (!WebTopic.TryParse(topic, out var t) || t.Kind != kind) continue;
            if (WebMessage.Open(Me.PrivateKey, t, payload) is { } content && WebMessage.TryReadId(payload, out var id)) result.Add((t, id, content));
        }
        return result;
    }

    /// <summary>The ids of each <c>ack</c> this device published, in order.</summary>
    public List<uint[]> AcksSent() => Sent(WebTopic.Ack).Select(m => WebMessage.ReadAck(m.Content)!.Ids).ToList();

    /// <summary>A sealed message to this device, as <paramref name="from"/> would send it, handed in as the relay would.</summary>
    public (WebTopic Topic, byte[] Payload, uint Id) Seal(MeshIdentity from, string kind, byte[] content, uint? id = null)
    {
        var topic = WebTopic.ForMessage(kind, Me.PublicKey, from.PublicKey);
        var messageId = id ?? MeshCrypto.NewPacketId();
        return (topic, WebMessage.Seal(from.PrivateKey, topic, messageId, content), messageId);
    }

    public void DeliverWeb(WebTopic topic, byte[] payload, DateTime? at = null)
        => Mqtt.Raise(m => m.WebMessageReceived += null, new WebDelivery(topic.Topic, payload, at ?? DateTimeOffset.FromUnixTimeMilliseconds(_relay.Next()).UtcDateTime));

    public Task ReplayWebAsync(WebTopic topic, byte[] payload, DateTime at) => Router.HandleReplayedAsync(topic.Topic, payload, at);

    public static async Task UntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var start = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - start > timeoutMs) throw new TimeoutException("The condition was not met in time.");
            await Task.Delay(5);
        }
    }

    /// <summary>The same assertion: nothing arrives for a while (queues are asynchronous).</summary>
    public static Task QuietAsync() => Task.Delay(150);
}

internal static class DirectTexts
{
    public static byte[] Text(string text, string name = "Sender", string? invite = null)
        => ServicesJson.Serialize(new WebText(text, 1, name, "SEND", invite));

    public static byte[] Ack(params uint[] ids) => ServicesJson.Serialize(new WebAck(ids));
}
