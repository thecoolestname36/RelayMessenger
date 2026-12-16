using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using RelayMessenger.Server.Services.Common.Access;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Server.Services.History.Hosted;
using RelayMessenger.Server.Services.History.Options;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan t) => _now += t;
}

/// <summary>A person: a proven key and its node.</summary>
internal sealed record Person(string Key, uint Node)
{
    public static Person New()
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        return new Person(key, HistoryKeys.NodeOf(key));
    }

    public HistoryCaller Caller => new(Key, Node);
}

/// <summary>The whole module without a relay: the real stores, service and ingest handler, mocked trust, hub and requests.</summary>
internal sealed class HistoryFixture : IDisposable
{
    public static readonly KeyedConversationId Fast = KeyedConversationId.ForChannel("LongFast", [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
    public static readonly KeyedConversationId Hiking = KeyedConversationId.ForChannel("Hiking", [9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9]);

    public const long Epoch = 1_000_000;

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
    public HistoryRelayState Relay { get; } = new();
    public KeptConversations Kept { get; }
    public HistoryService Service { get; }
    public HistoryIngest Ingest { get; }
    public List<KeyedConversationId> Nudges { get; } = [];
    public List<KeyedConversationId> UnkeptEvents { get; } = [];

    public HistoryFixture(bool enabled = true, int maxPackets = 50_000, bool connected = true, bool persist = false, IHistoryRepository? repository = null)
    {
        Options = new HistoryOptions { Enabled = enabled, MaxPackets = maxPackets };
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
        Kept = new KeptConversations(opts, Keep, NullLogger<KeptConversations>.Instance);
        Kept.Unkept += UnkeptEvents.Add;
        Hub.Setup(h => h.StatusChangedAsync(It.IsAny<KeyedConversationId>(), It.IsAny<CancellationToken>()))
            .Callback<KeyedConversationId, CancellationToken>((c, _) => Nudges.Add(c))
            .Returns(Task.CompletedTask);
        Requests.Setup(r => r.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((AccessRequestState?)null);
        Trusted.Setup(t => t.GetTrustAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(TrustLevel.None);
        Service = new HistoryService(opts, Keep, Flaky, Relay, Kept, Hub.Object, Requests.Object, Time, NullLogger<HistoryService>.Instance);
        Ingest = new HistoryIngest(Keep, Flaky, Trusted.Object, Relay, NullLogger<HistoryIngest>.Instance);
        if (connected) Connect();
    }

    /// <summary>Reopens the state file as a new process would (a new keep store; the repository stays, it has no file).</summary>
    public IKeepStore ReloadKeep() => Keep = new JsonKeepStore(StatePath, NullLogger<JsonKeepStore>.Instance);

    /// <summary>A CONNACK; the first one says it is <see cref="Epoch"/> now. Synchronous: the repository answers from memory.</summary>
    public void Connect(long serverTimeMs = Epoch)
        => Ingest.OnConnectedAsync(new RelayConnected(serverTimeMs, Time.GetUtcNow()), CancellationToken.None).GetAwaiter().GetResult();

    public static Dictionary<string, string> Props(string source, long? relayTime, string? key = null)
    {
        var p = new Dictionary<string, string> { [RelayProperties.Source] = source };
        if (relayTime is { } t) p[RelayProperties.Time] = t.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (key is not null) p[RelayProperties.Key] = key;
        return p;
    }

    public Task FeedAsync(string topic, byte[] payload, IReadOnlyDictionary<string, string> props)
        => Ingest.OnPacketAsync(new RelayPacket(topic, payload, props, Time.GetUtcNow()), CancellationToken.None);

    /// <summary>A radio's channel packet at relay time <paramref name="at"/>.</summary>
    public Task FeedChannelAsync(KeyedConversationId c, uint from, uint id, long at, string source = RelayProperties.SourceRadio, string? key = null, bool decoded = false)
        => FeedAsync(TestEnvelope.ChannelTopic(c.ChannelName!), TestEnvelope.Channel(from, id, c.ChannelName!, c.ChannelHash, decoded), Props(source, at, key));

    public Task FeedDirectAsync(uint from, uint to, uint id, long at, string source = RelayProperties.SourceRadio)
        => FeedAsync(TestEnvelope.DirectTopic, TestEnvelope.Direct(from, to, id), Props(source, at));

    /// <summary>Keeps a channel as an admin.</summary>
    public async Task KeepAsync(KeyedConversationId c)
        => Assert.True((await Service.KeepAsync(new HistoryCaller("admin", 1), c.ToString())).IsOk);

    public async Task<IReadOnlyList<HistoryPacket>> AllAsync(Person who, params KeyedConversationId[] conversations)
    {
        var page = await Service.PageAsync(who.Caller, new HistoryPageRequest(conversations.Select(c => new PageConversation(c.ToString())).ToArray(), 0, null, 500));
        Assert.True(page.IsOk);
        return page.Value.Packets;
    }

    public void Dispose()
    {
        if (_dir is not null) try { Directory.Delete(_dir, true); } catch (IOException) { }
    }
}
