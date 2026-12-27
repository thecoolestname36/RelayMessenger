using System.Buffers.Binary;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.History.Hosted;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Server.Services.History.Storage.Remote;
using RelayMessenger.Server.Store.UnitTests;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>A manual clock. <see cref="SetClock"/> changes the time of day, as a time sync would, <see cref="RunAhead"/> the counter, as a virtual machine's may; time passes with <see cref="Advance"/>.</summary>
internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    private long _elapsed;
    public override DateTimeOffset GetUtcNow() => _now;
    public override long GetTimestamp() => _elapsed;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public void Advance(TimeSpan t) { _now += t; _elapsed += t.Ticks; }
    public void SetClock(DateTimeOffset now) => _now = now;
    public void RunAhead(TimeSpan by) => _elapsed += by.Ticks;
}

/// <summary>The network between Relay Services and the store: while <see cref="Down"/>, no call arrives.</summary>
internal sealed class StoreLink(HttpMessageHandler store) : DelegatingHandler(store)
{
    public bool Down { get; set; }

    /// <summary>Runs before a call goes out, to put something in between.</summary>
    public Func<string, Task>? Before { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Before is { } before) await before(request.RequestUri!.AbsolutePath);
        return Down ? throw new HttpRequestException("The store is down.") : await base.SendAsync(request, ct);
    }
}

/// <summary>
/// The whole module without a relay, against the real store in process: the real service, rule and ingest handler, a faked Access
/// and a mocked hub.
/// </summary>
internal sealed class HistoryFixture : IDisposable
{
    /// <summary>The Broadcast sides of two channels; <see cref="Chans.DirectSide"/> has their Direct sides.</summary>
    public static readonly KeyedConversationId Fast = Chans.Make("LongFast", [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
    public static readonly KeyedConversationId Hiking = Chans.Make("Hiking", [9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9]);

    /// <summary>The relay's time at the first CONNACK: zero, so the tests' small packet times come after it, as a packet's time always does.</summary>
    public const long Epoch = 0;

    private readonly bool _ownsStore, _ownsState;

    public ManualTime Time { get; } = new(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
    public Mock<IHubNotifier> Hub { get; } = new();
    public FakeApprovals Approvals { get; } = new();

    /// <summary>The store process.</summary>
    public TestStore Store { get; }

    /// <summary>What the service, the rule and the ingest reach the store through.</summary>
    public StoreLink Link { get; }

    /// <summary>A look into the store of the test's own, also while <see cref="Link"/> is down.</summary>
    public IHistoryRepository Repository { get; }
    public HistoryRelayState Relay { get; }

    /// <summary>The folder of Relay Services' state files.</summary>
    public string State { get; }
    public ChannelMembers Members { get; }
    public IMembership Membership { get; } = new ServiceCollection().AddMembership().BuildServiceProvider().GetRequiredService<IMembership>();
    public HistoryApprovalRule Rule { get; }
    public HistoryService Service { get; }
    public HistoryIngest Ingest { get; }
    public List<KeyedConversationId> Nudges { get; } = [];

    /// <param name="store">The store of an earlier fixture, which is then its own to dispose: Relay Services restarted.</param>
    /// <param name="state">The state folder of an earlier fixture, which is then its own to delete.</param>
    public HistoryFixture(int maxPackets = 50_000, bool connected = true, TestStore? store = null, string? state = null)
    {
        _ownsState = state is null;
        State = state ?? Directory.CreateTempSubdirectory("history-").FullName;
        Members = new ChannelMembers(Path.Combine(State, ChannelMembers.FileName), NullLogger<ChannelMembers>.Instance);
        _ownsStore = store is null;
        Store = store ?? TestStore.Start(maxPackets: maxPackets);
        Repository = Store.Repository(null);
        Link = new StoreLink(Store.Handler());
        var repository = new RemoteHistoryRepository(new HttpClient(Link) { BaseAddress = new Uri("http://store") }, null, Time);
        Hub.Setup(h => h.StatusChangedAsync(It.IsAny<KeyedConversationId>(), It.IsAny<CancellationToken>()))
            .Callback<KeyedConversationId, CancellationToken>((c, _) => Nudges.Add(c))
            .Returns(Task.CompletedTask);
        Relay = new HistoryRelayState(Time);
        var approved = new ApprovedHistory(Approvals);
        var cleanup = new HistoryCleanup(repository, Members, NullLogger<HistoryCleanup>.Instance);
        Rule = new HistoryApprovalRule(isOn: true, cleanup, Members, Hub.Object, NullLogger<HistoryApprovalRule>.Instance);
        Service = new HistoryService(approved, repository, cleanup, Members, Relay, Membership, Hub.Object, NullLogger<HistoryService>.Instance);
        Ingest = new HistoryIngest(approved, repository, cleanup, Members, Relay, NullLogger<HistoryIngest>.Instance);
        if (connected) Connect();
    }

    /// <summary>A CONNACK; the first one says it is <see cref="Epoch"/> now.</summary>
    public void Connect(long serverTimeMs = Epoch)
        => Ingest.OnConnectedAsync(new RelayConnected(serverTimeMs, Moment.Now(Time)), CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>The store answers again, and Relay Services asks it again.</summary>
    public void StoreIsBack()
    {
        Link.Down = false;
        Time.Advance(RemoteHistoryRepository.RetryAfter);
    }

    // ---- Approvals, as Access handles them ----

    /// <summary>An admin says yes to history for a conversation with these sides, or for one more side of it: the rule is asked first.</summary>
    public async Task<string?> TryApproveAsync(params KeyedConversationId[] sides)
    {
        var refusal = await Rule.CheckAsync(ApprovalKinds.History, sides, [.. Approvals.Of(ApprovalKinds.History).Except(sides)]);
        if (refusal is null) Approvals.Add(ApprovalKinds.History, sides);
        return refusal;
    }

    public async Task ApproveAsync(params KeyedConversationId[] sides) => Assert.Null(await TryApproveAsync(sides));

    /// <summary>An admin takes the approval back, or one of the two people ends it: the rule is told after it is gone.</summary>
    public async Task TakeBackAsync(params KeyedConversationId[] sides)
    {
        Approvals.Remove(ApprovalKinds.History, sides);
        await Rule.OnGoneAsync(ApprovalKinds.History, sides, Approvals.Of(ApprovalKinds.History));
    }

    // ---- Packets ----

    public static Dictionary<string, string> Props(string source, long? relayTime, string? key = null)
    {
        var p = new Dictionary<string, string> { [RelayProperties.Source] = source };
        if (relayTime is { } t) p[RelayProperties.Time] = t.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (key is not null) p[RelayProperties.Key] = key;
        return p;
    }

    public Task FeedAsync(string topic, byte[] payload, IReadOnlyDictionary<string, string> props)
        => Ingest.OnPacketAsync(new RelayPacket(topic, payload, props), CancellationToken.None);

    /// <summary>A radio's packet on a channel's Broadcast side at relay time <paramref name="at"/>.</summary>
    public Task FeedChannelAsync(KeyedConversationId c, uint from, uint id, long at, string source = RelayProperties.SourceRadio, string? key = null, bool decoded = false)
        => FeedAsync(TestEnvelope.ChannelTopic(c.ChannelName!), TestEnvelope.Channel(from, id, c.ChannelName!, c.ChannelHash, decoded), Props(source, at, key));

    public Task FeedDirectAsync(uint from, uint to, uint id, long at, string source = RelayProperties.SourceRadio)
        => FeedAsync(TestEnvelope.DirectTopic, TestEnvelope.Direct(from, to, id), Props(source, at));

    /// <summary>
    /// A PKI packet a web session sent (relay source <c>web-proven</c>, stamped with the sender's key); <paramref name="appTo"/>
    /// is the <c>app-to</c> header, by default the recipient's key.
    /// </summary>
    public Task FeedPkiAsync(Person from, Person to, uint id, long at, string? appTo = null, bool withAppTo = true, string source = RelayProperties.SourceWebProven)
    {
        var props = Props(source, at, from.Key);
        if (withAppTo) props[AppHeaders.To] = appTo ?? to.Hex;
        return FeedAsync(TestEnvelope.DirectTopic, TestEnvelope.Direct(from.Node, to.Node, id), props);
    }

    /// <summary>The payload of a message on <c>web/</c> as History reads it: version and id in the clear, the rest sealed.</summary>
    public static byte[] WebPayload(uint id, int length = 60)
    {
        var bytes = new byte[length];
        bytes[0] = WebMessage.Version;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(1), id);
        return bytes;
    }

    /// <summary>A message on <c>web/</c>, from the proven session of its <c>from</c> unless said otherwise.</summary>
    public Task FeedWebAsync(WebTopic topic, uint id, long at, string source = RelayProperties.SourceWebProven, string? key = null, byte[]? payload = null)
        => FeedAsync(topic.Topic, payload ?? WebPayload(id), Props(source, at, key ?? Convert.ToBase64String(topic.FromKey)));

    /// <summary>A text on a channel's Direct side.</summary>
    public Task FeedDirectChannelAsync(KeyedConversationId directSide, Person from, uint id, long at)
        => FeedWebAsync(WebTopic.ForChannel(WebTopic.Text, directSide.ChannelId!, from.PublicKey), id, at);

    /// <summary>A member says in the channel that they made this link; <paramref name="link"/> is what the header says, null for no header.</summary>
    public Task FeedShareAsync(KeyedConversationId directSide, Person from, uint id, long at, string? link)
    {
        var props = Props(RelayProperties.SourceWebProven, at, from.Key);
        if (link is not null) props[AppHeaders.Link] = link;
        return FeedAsync(WebTopic.ForChannel(WebTopic.Share, directSide.ChannelId!, from.PublicKey).Topic, WebPayload(id), props);
    }

    // ---- What a person's app asks ----

    /// <summary>The person's app syncs with these conversations: where it joins the channels among them that are approved.</summary>
    public async Task<HistorySyncResponse> SyncAsync(Person who, params KeyedConversationId[] conversations)
    {
        var sync = await Service.SyncAsync(who.Caller, Chans.Sync(who, conversations));
        Assert.True(sync.IsOk);
        return sync.Value;
    }

    /// <summary>Everything stored of these conversations that this person is given.</summary>
    public async Task<IReadOnlyList<HistoryPacket>> AllAsync(Person who, params KeyedConversationId[] conversations)
    {
        var page = await Service.PageAsync(who.Caller, new HistoryPageRequest(conversations.Select(c => Chans.Entry(who, c)).ToArray(), 0, null, 500));
        Assert.True(page.IsOk);
        return page.Value.Packets;
    }

    /// <summary>What the store holds in one bucket, newest first.</summary>
    public async Task<IReadOnlyList<StoredPacket>> StoredAsync(RelayMessenger.Shared.ConversationId bucket)
        => (await Repository.GetPageAsync([new PageSource(bucket, 0)], null, 500)).Packets;

    public void Dispose()
    {
        Link.Dispose();
        if (_ownsStore) Store.Dispose();
        if (_ownsState) Directory.Delete(State, recursive: true);
    }
}
