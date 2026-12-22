using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using RelayMessenger.Server.Services.Common.Access;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Server.Services.History.Hosted;
using RelayMessenger.Server.Services.History.Options;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Server.Services.History.Storage;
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

/// <summary>The whole module without a relay: the real stores, service and ingest handler, mocked trust, hub and requests.</summary>
internal sealed class HistoryFixture : IDisposable
{
    public static readonly KeyedConversationId Fast = Chans.Make("LongFast", [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
    public static readonly KeyedConversationId Hiking = Chans.Make("Hiking", [9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9]);

    /// <summary>The admin who keeps channels in the tests (it is a member of the channel it keeps, with its own certificate).</summary>
    public static readonly Person Admin = Person.New();

    /// <summary>The relay's time at the first CONNACK: zero, so the tests' small packet times come after it, as a packet's time always does.</summary>
    public const long Epoch = 0;

    private readonly string? _dir;

    public ManualTime Time { get; } = new(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
    public Mock<IHubNotifier> Hub { get; } = new();
    public Mock<IAccessRequestLookup> Requests { get; } = new();
    public Mock<ITrustedUsers> Trusted { get; } = new();
    public HistoryOptions Options { get; }
    public string? StatePath { get; }
    public IKeepStore Keep { get; private set; }
    public IHistoryRepository Repository { get; }

    /// <summary>The same repository as the service and the ingest see it; <see cref="FlakyRepository.Down"/> makes it a store that does not answer.</summary>
    public FlakyRepository Flaky { get; }
    public HistoryRelayState Relay { get; }
    public KeptConversations Kept { get; }
    public IMembership Membership { get; } = new ServiceCollection().AddMembership().BuildServiceProvider().GetRequiredService<IMembership>();
    public HistoryService Service { get; }
    public HistoryIngest Ingest { get; }
    public List<KeyedConversationId> Nudges { get; } = [];

    public HistoryFixture(int maxPackets = 50_000, bool connected = true, bool persist = false, IHistoryRepository? repository = null)
    {
        Options = new HistoryOptions { MaxPackets = maxPackets };
        if (persist)
        {
            _dir = Path.Combine(Path.GetTempPath(), "history-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            StatePath = Path.Combine(_dir, "history.json");
        }
        Keep = new JsonKeepStore(StatePath, NullLogger<JsonKeepStore>.Instance);
        Repository = repository ?? new MemoryHistoryRepository(maxPackets);
        Flaky = new FlakyRepository(Repository);
        var opts = new OptionsWrapper<HistoryOptions>(Options);
        Kept = new KeptConversations(opts, Keep);
        Hub.Setup(h => h.StatusChangedAsync(It.IsAny<KeyedConversationId>(), It.IsAny<CancellationToken>()))
            .Callback<KeyedConversationId, CancellationToken>((c, _) => Nudges.Add(c))
            .Returns(Task.CompletedTask);
        Requests.Setup(r => r.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((AccessRequestState?)null);
        Trusted.Setup(t => t.GetTrustAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(TrustLevel.None);
        Relay = new HistoryRelayState(Time);
        Service = new HistoryService(Keep, Flaky, Relay, Membership, Hub.Object, Requests.Object, Time, NullLogger<HistoryService>.Instance);
        Ingest = new HistoryIngest(Keep, Flaky, Trusted.Object, Relay, NullLogger<HistoryIngest>.Instance);
        if (connected) Connect();
    }

    /// <summary>Reopens the state file as a new process would (a new keep store; the repository stays, it has no file).</summary>
    public IKeepStore ReloadKeep() => Keep = new JsonKeepStore(StatePath, NullLogger<JsonKeepStore>.Instance);

    /// <summary>A CONNACK; the first one says it is <see cref="Epoch"/> now. Synchronous: the repository answers from memory.</summary>
    public void Connect(long serverTimeMs = Epoch)
        => Ingest.OnConnectedAsync(new RelayConnected(serverTimeMs, Moment.Now(Time)), CancellationToken.None).GetAwaiter().GetResult();

    public static Dictionary<string, string> Props(string source, long? relayTime, string? key = null)
    {
        var p = new Dictionary<string, string> { [RelayProperties.Source] = source };
        if (relayTime is { } t) p[RelayProperties.Time] = t.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (key is not null) p[RelayProperties.Key] = key;
        return p;
    }

    public Task FeedAsync(string topic, byte[] payload, IReadOnlyDictionary<string, string> props)
        => Ingest.OnPacketAsync(new RelayPacket(topic, payload, props), CancellationToken.None);

    /// <summary>A radio's channel packet at relay time <paramref name="at"/>.</summary>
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

    /// <summary>Keeps a channel as the admin, on the admin's own certificate.</summary>
    public async Task KeepAsync(KeyedConversationId c)
        => Assert.True((await Service.KeepAsync(Admin.Caller, Chans.Keep(Admin, c))).IsOk);

    public async Task<IReadOnlyList<HistoryPacket>> AllAsync(Person who, params KeyedConversationId[] conversations)
    {
        var page = await Service.PageAsync(who.Caller, new HistoryPageRequest(conversations.Select(c => Chans.Page(who, c)).ToArray(), 0, null, 500));
        Assert.True(page.IsOk);
        return page.Value.Packets;
    }

    public void Dispose()
    {
        if (_dir is not null) try { Directory.Delete(_dir, true); } catch (IOException) { }
    }
}
