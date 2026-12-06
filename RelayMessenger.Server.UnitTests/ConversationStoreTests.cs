using System.Buffers.Binary;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RelayMessenger.Shared;
using Xunit;
using RelayMessenger.Server.Access;
using RelayMessenger.Server.History;
using RelayMessenger.Server.Settings;

namespace RelayMessenger.Server.UnitTests;

/// <summary>Hand-encoded ServiceEnvelopes with the plain fields the relay reads (channel name and hash, from, to, id).</summary>
internal static class HistoryEnvelope
{
    public static byte[] Build(uint from, uint id, string channelId = "LongFast", byte channelHash = 8, uint to = 0xFFFFFFFF, uint priority = 0)
    {
        var packet = new List<byte>();
        packet.Add(0x0D); packet.AddRange(Fixed32(from));              // from = 1
        packet.Add(0x15); packet.AddRange(Fixed32(to));                // to = 2
        packet.Add(0x18); packet.AddRange(Varint(channelHash));        // channel = 3
        packet.Add(0x2A); packet.Add(4); packet.AddRange(new byte[4]); // encrypted = 5
        packet.Add(0x35); packet.AddRange(Fixed32(id));                // id = 6
        packet.Add(0x40); packet.AddRange(Varint(1));                  // rx_time-ish varint (field 8) to be skipped
        packet.Add(0x59); packet.AddRange(new byte[8]);                // a fixed64 (field 11) to be skipped
        if (priority != 0) { packet.Add(0x58); packet.AddRange(Varint(priority)); } // priority = 11 (a varint; the fixed64 above is another tag)

        var env = new List<byte> { 0x0A };                             // packet = 1
        env.AddRange(Varint((uint)packet.Count));
        env.AddRange(packet);
        var name = Encoding.UTF8.GetBytes(channelId);
        env.Add(0x12); env.AddRange(Varint((uint)name.Length)); env.AddRange(name); // channel_id = 2
        env.Add(0x1A); env.Add(5); env.AddRange("!gate"u8.ToArray());               // gateway_id = 3
        return env.ToArray();
    }

    private static byte[] Fixed32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }

    private static byte[] Varint(uint v)
    {
        var l = new List<byte>();
        while (v >= 0x80) { l.Add((byte)(v | 0x80)); v >>= 7; }
        l.Add((byte)v);
        return l.ToArray();
    }
}

public sealed class ConversationStoreTests : IDisposable
{
    private const string Topic = "msh/US/2/e/LongFast/!gate";
    private static readonly ConversationId Fast = ConversationId.Channel("LongFast", 8);
    private static readonly ConversationId Hiking = ConversationId.Channel("Hiking", 61);

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan t) => _now += t;
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "conv-store-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTime _time = new(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
    private readonly RelayStateStore _state;

    public ConversationStoreTests()
    {
        Directory.CreateDirectory(_dir);
        _state = new RelayStateStore(Path.Combine(_dir, "leases.json"), NullLogger<RelayStateStore>.Instance, _time);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void NextStamp_IsWholeMilliseconds_AndNeverRepeats()
    {
        var s = Create();
        _time.Advance(TimeSpan.FromTicks(1234)); // a sub-millisecond clock
        var a = s.NextStamp();
        var b = s.NextStamp(); // same clock reading
        Assert.Equal(0, a.Ticks % TimeSpan.TicksPerMillisecond);
        Assert.Equal(a.AddMilliseconds(1), b);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new DateTimeOffset(_time.GetUtcNow().UtcDateTime).ToUnixTimeMilliseconds(), new DateTimeOffset(s.NextStamp()).ToUnixTimeMilliseconds());
    }

    [Fact]
    public void SeenTime_FromTheNewestPacketsStamp_CountsNothingNewer()
    {
        var s = Create(kept: Fast);
        _time.Advance(TimeSpan.FromTicks(5678));
        var stamp = s.NextStamp();
        Assert.True(s.Add(Topic, HistoryEnvelope.Build(0x11, 1), trusted: true, stamp));
        var seen = DateTimeOffset.FromUnixTimeMilliseconds(new DateTimeOffset(stamp).ToUnixTimeMilliseconds()).UtcDateTime;
        Assert.Equal(0, s.Status(Fast, seen).Newer);
    }

    private ConversationStore Create(int max = 50_000, params ConversationId[] kept)
    {
        foreach (var k in kept) _state.AddKept(k, "!admin");
        return new ConversationStore(Options.Create(new HistoryOptions { MaxPackets = max }), _state, _time);
    }

    private static bool AddPkt(ConversationStore s, uint from, uint id, bool trusted = true, string ch = "LongFast", byte hash = 8, DateTime? at = null)
        => s.Add($"msh/US/2/e/{ch}/!gate", HistoryEnvelope.Build(from, id, ch, hash), trusted, at);

    // ---- envelope parsing ----

    [Fact]
    public void TryReadEnvelope_ReadsChannelPacket()
    {
        Assert.True(MeshEnvelope.TryRead(Topic, HistoryEnvelope.Build(0xAABBCCDD, 0x1234, "LongFast", 200), out var c, out var from, out var id));
        Assert.Equal(ConversationId.Channel("LongFast", 200), c);
        Assert.Equal(0xAABBCCDDu, from);
        Assert.Equal(0x1234u, id);
    }

    [Fact]
    public void TryReadEnvelope_PkiTopicWithRealRecipient_IsDirect_AndNormalized()
    {
        var payload = HistoryEnvelope.Build(0x200, 5, "PKI", 0, to: 0x100);
        Assert.True(MeshEnvelope.TryRead("msh/US/2/e/PKI/!gate", payload, out var c, out var from, out _));
        Assert.Equal(ConversationId.Direct(0x100, 0x200), c);
        Assert.Equal(0x200u, from);
    }

    [Fact]
    public void TryReadEnvelope_ChannelIdPkiOnAnotherTopic_IsDirect()
    {
        var payload = HistoryEnvelope.Build(0x200, 5, "PKI", 0, to: 0x100);
        Assert.True(MeshEnvelope.TryRead("msh/US/2/e/Other/!gate", payload, out var c, out _, out _));
        Assert.True(c.IsDirect);
    }

    [Fact]
    public void TryReadEnvelope_BroadcastOrSelfPki_IsRejected()
    {
        Assert.False(MeshEnvelope.TryRead("msh/US/2/e/PKI/!g", HistoryEnvelope.Build(0x200, 5, "PKI", 0), out _, out _, out _));
        Assert.False(MeshEnvelope.TryRead("msh/US/2/e/PKI/!g", HistoryEnvelope.Build(0x200, 5, "PKI", 0, to: 0x200), out _, out _, out _));
        Assert.False(MeshEnvelope.TryRead("msh/US/2/e/PKI/!g", HistoryEnvelope.Build(0x200, 5, "PKI", 0, to: 0), out _, out _, out _));
    }

    [Theory]
    [InlineData("other/topic")]
    [InlineData("msh/US/2/json/LongFast/!x")]
    public void TryReadEnvelope_RejectsWrongTopics(string topic)
        => Assert.False(MeshEnvelope.TryRead(topic, HistoryEnvelope.Build(1, 1), out _, out _, out _));

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0x0A, 0xFF })]
    [InlineData(new byte[] { 0x12, 0x01, 0x41 })]
    [InlineData(new byte[] { 0x0A, 0x02, 0x0D, 0x01 })]
    [InlineData(new byte[] { 0xFF, 0xFF, 0xFF })]
    public void TryReadEnvelope_RejectsGarbage(byte[] data)
        => Assert.False(MeshEnvelope.TryRead(Topic, data, out _, out _, out _));

    [Fact]
    public void TryReadEnvelope_RejectsEmptyOrInvalidChannelName()
    {
        Assert.False(MeshEnvelope.TryRead(Topic, HistoryEnvelope.Build(1, 1, ""), out _, out _, out _));
        Assert.False(MeshEnvelope.TryRead(Topic, HistoryEnvelope.Build(1, 1, new string('x', 40)), out _, out _, out _));
    }

    // ---- storing ----

    [Fact]
    public void Add_NotKeptConversation_IsNotStored()
    {
        var s = Create(kept: Hiking);
        Assert.False(AddPkt(s, 1, 1)); // LongFast is not kept
        Assert.Equal(0, s.Overview().TotalPackets);
        Assert.False(s.Add(Topic, new byte[] { 1, 2, 3 }, true));
    }

    [Fact]
    public void Add_StoresSamePacketOnceEvenViaTwoGateways()
    {
        var s = Create(kept: Fast);
        Assert.True(AddPkt(s, 1, 100));
        Assert.False(s.Add("msh/US/2/e/LongFast/!other", HistoryEnvelope.Build(1, 100), true));
        Assert.True(AddPkt(s, 2, 100));  // another sender
        Assert.True(AddPkt(s, 1, 0));    // id 0 is never a duplicate
        Assert.True(AddPkt(s, 1, 0));
        Assert.Equal(4, s.Overview().TotalPackets);
    }

    [Fact]
    public void Add_RecordsTrustTimeAndFields()
    {
        var s = Create(kept: Fast);
        var at = new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);
        Assert.True(AddPkt(s, 7, 9, trusted: false, at: at));
        var p = Assert.Single(s.Fetch(Fast, null, null, 10, out _));
        Assert.False(p.Trusted);
        Assert.Equal(at, p.ReceivedUtc);
        Assert.Equal(7u, p.From);
        Assert.Equal(9u, p.Id);
        Assert.Equal(Fast, p.Conversation);
        Assert.Equal(Topic, p.Topic);
    }

    // ---- fetch ----

    private ConversationStore Filled(int n)
    {
        var s = Create(kept: Fast);
        for (uint i = 1; i <= n; i++) { AddPkt(s, 1, i); _time.Advance(TimeSpan.FromSeconds(1)); }
        return s; // packet i stored at start + (i-1) s
    }

    private DateTime T(int secondsFromStart) => _time.GetUtcNow().UtcDateTime.AddSeconds(secondsFromStart);

    [Fact]
    public void Fetch_ReturnsNewestPage_OldestFirst_WithMoreFlag()
    {
        var s = Filled(10);
        var page = s.Fetch(Fast, null, null, 4, out var more);
        Assert.Equal(new uint[] { 7, 8, 9, 10 }, page.Select(p => p.Id));
        Assert.True(more);

        var all = s.Fetch(Fast, null, null, 10, out more);
        Assert.Equal(10, all.Count);
        Assert.False(more);
    }

    [Fact]
    public void Fetch_PagesBackwardWithBefore()
    {
        var s = Filled(10);
        var first = s.Fetch(Fast, null, null, 4, out _);
        var second = s.Fetch(Fast, null, first[0].ReceivedUtc, 4, out var more);
        Assert.Equal(new uint[] { 3, 4, 5, 6 }, second.Select(p => p.Id));
        Assert.True(more);
        var third = s.Fetch(Fast, null, second[0].ReceivedUtc, 4, out more);
        Assert.Equal(new uint[] { 1, 2 }, third.Select(p => p.Id));
        Assert.False(more);
    }

    [Fact]
    public void Fetch_SinceIsExclusive_AndMoreIgnoresOlderThanSince()
    {
        var s = Filled(10);
        var page = s.Fetch(Fast, T(-10 + 4), null, 3, out var more);
        Assert.Equal(new uint[] { 8, 9, 10 }, page.Select(p => p.Id));
        Assert.True(more); // packets 6 and 7 match and are older than the page
        var rest = s.Fetch(Fast, T(-10 + 8), null, 10, out more);
        Assert.Equal(new uint[] { 10 }, rest.Select(p => p.Id));
        Assert.False(more);
    }

    [Fact]
    public void Fetch_ClampsLimit_AndUnknownConversationIsEmpty()
    {
        var s = Filled(3);
        Assert.Single(s.Fetch(Fast, null, null, 0, out var more));
        Assert.True(more);
        Assert.Equal(3, s.Fetch(Fast, null, null, int.MaxValue, out more).Count);
        Assert.Empty(s.Fetch(Hiking, null, null, 10, out more));
        Assert.False(more);
    }

    // ---- status ----

    [Fact]
    public void Status_ReportsKeptAndNewer()
    {
        var s = Filled(10);
        var st = s.Status(Fast, null);
        Assert.True(st.Stored);
        Assert.True(st.Kept);
        Assert.Equal(10, st.Newer);
        Assert.Equal(Fast.ToString(), st.Conversation);
        Assert.NotNull(st.NewestMs);
        Assert.Equal(new DateTimeOffset(T(-1)).ToUnixTimeMilliseconds(), st.NewestMs);
        Assert.Equal(3, s.Status(Fast, T(-10 + 6)).Newer); // after packet 7's time: 8, 9, 10
        Assert.Equal(0, s.Status(Fast, T(0)).Newer);
    }

    [Theory]
    [InlineData(0u, 1)]    // UNSET: what the web client sends
    [InlineData(64u, 1)]   // DEFAULT: a text message
    [InlineData(70u, 1)]   // RELIABLE
    [InlineData(10u, 0)]   // BACKGROUND: NodeInfo, position, telemetry
    [InlineData(1u, 0)]    // MIN
    public void Status_BackgroundTraffic_DoesNotCountAsNewer(uint priority, int expectedNewer)
    {
        var s = Create(kept: Fast);
        Assert.True(s.Add(Topic, HistoryEnvelope.Build(0x200, 1, priority: priority), trusted: true));
        Assert.Equal(expectedNewer, s.Status(Fast, null).Newer);
        Assert.Single(s.Fetch(Fast, null, null, 10, out _)); // still stored and fetchable: only the dot ignores it
    }

    [Fact]
    public void Status_NotKeptConversation_IsEmpty()
    {
        var st = Create(kept: Fast).Status(Hiking, null);
        Assert.False(st.Stored);
        Assert.False(st.Kept);
        Assert.Equal(0, st.Newer);
        Assert.Null(st.NewestMs);
    }

    [Fact]
    public void Status_NewerIsCappedAt999()
    {
        var s = Create(kept: Fast);
        for (uint i = 1; i <= 1200; i++) AddPkt(s, 1, i);
        Assert.Equal(999, s.Status(Fast, null).Newer);
    }

    // ---- keep / unkeep / purge ----

    [Fact]
    public void Keep_Unkeep_Purge_RaiseStatusChanged_AndDeletePackets()
    {
        var s = Create();
        var changed = new List<ConversationId>();
        s.StatusChanged += changed.Add;

        Assert.True(s.Keep(Fast, "!admin"));
        Assert.False(s.Keep(Fast, "!admin"));
        Assert.False(s.Keep(ConversationId.Direct(1, 2), "!admin"));
        Assert.Equal(new[] { Fast }, changed);

        AddPkt(s, 1, 1); AddPkt(s, 1, 2);
        Assert.Equal(2, s.Purge(Fast));
        Assert.Equal(0, s.Purge(Fast));
        Assert.Equal(new[] { Fast, Fast }, changed);
        Assert.True(s.Status(Fast, null).Kept); // purge does not unkeep

        AddPkt(s, 1, 3);
        Assert.True(s.Unkeep(Fast));
        Assert.False(s.Unkeep(Fast));
        Assert.Equal(3, changed.Count);
        Assert.Empty(s.Fetch(Fast, null, null, 10, out _));
        Assert.Equal(0, s.Overview().TotalPackets);
        Assert.False(AddPkt(s, 1, 4)); // no longer kept
    }

    [Fact]
    public void Purge_Null_ClearsEverything_AndAllowsSamePacketsAgain()
    {
        var s = Create(kept: [Fast, Hiking]);
        AddPkt(s, 1, 1); AddPkt(s, 1, 2, ch: "Hiking", hash: 61);
        var changed = new List<ConversationId>();
        s.StatusChanged += changed.Add;
        Assert.Equal(2, s.Purge(null));
        Assert.Equal(2, changed.Count);
        Assert.Equal(0, s.Overview().TotalPackets);
        Assert.True(AddPkt(s, 1, 1)); // dedupe keys were cleared too
    }

    [Fact]
    public void Overview_ListsKeptAndUsage()
    {
        var s = Create(1234, Fast, Hiking);
        AddPkt(s, 1, 1); AddPkt(s, 2, 2, trusted: false);
        var o = s.Overview();
        Assert.Equal(1234, o.MaxPackets);
        Assert.Equal(2, o.TotalPackets);
        Assert.Equal(2, o.Kept.Length);
        Assert.Equal("!admin", o.Kept[0].By);
        var u = Assert.Single(o.Usage);
        Assert.Equal(Fast.ToString(), u.Conversation);
        Assert.Equal(2, u.Packets);
        Assert.Equal(1, u.Untrusted);
        Assert.NotNull(u.OldestMs);
        Assert.NotNull(u.NewestMs);
    }

    // ---- removal order ----

    [Fact]
    public void Full_RemovesOldestUntrusted_FromConversationWithMostUntrusted()
    {
        var s = Create(6, Fast, Hiking);
        AddPkt(s, 1, 1, trusted: true);                                  // Fast: trusted
        AddPkt(s, 2, 2, trusted: false);                                 // Fast untrusted (id 2)
        AddPkt(s, 3, 3, trusted: false, ch: "Hiking", hash: 61);         // Hiking untrusted (id 3)
        AddPkt(s, 3, 4, trusted: false, ch: "Hiking", hash: 61);         // Hiking untrusted (id 4)
        AddPkt(s, 4, 5, trusted: true, ch: "Hiking", hash: 61);
        AddPkt(s, 5, 6, trusted: true);
        Assert.Equal(6, s.Overview().TotalPackets);

        AddPkt(s, 6, 7, trusted: true); // over: Hiking holds the most untrusted, so its oldest untrusted (id 3) goes
        var hiking = s.Fetch(Hiking, null, null, 10, out _).Select(p => p.Id).ToArray();
        Assert.Equal(new uint[] { 4, 5 }, hiking);
        Assert.Equal(new uint[] { 1, 2, 6, 7 }, s.Fetch(Fast, null, null, 10, out _).Select(p => p.Id));
        Assert.Equal(6, s.Overview().TotalPackets);
    }

    [Fact]
    public void Full_AllTrusted_RemovesBusiestSendersOldest_FromBiggestConversation()
    {
        var s = Create(7, Fast, Hiking);
        AddPkt(s, 1, 1); AddPkt(s, 1, 2); AddPkt(s, 1, 3);   // Fast: sender 1 x3
        AddPkt(s, 2, 4); AddPkt(s, 2, 5);                    // Fast: sender 2 x2
        AddPkt(s, 9, 6, ch: "Hiking", hash: 61);             // Hiking: 2 packets
        AddPkt(s, 9, 7, ch: "Hiking", hash: 61);

        AddPkt(s, 3, 8); // total 8 > 7: biggest = Fast (6), its busiest sender = 1, oldest = id 1
        Assert.Equal(new uint[] { 2, 3, 4, 5, 8 }, s.Fetch(Fast, null, null, 10, out _).Select(p => p.Id));
        Assert.Equal(2, s.Fetch(Hiking, null, null, 10, out _).Count);
    }

    [Fact]
    public void Flooding_SenderAndBusyConversation_TrimThemselves_QuietOneKeepsItsPackets()
    {
        var s = Create(20, Fast, Hiking);
        for (uint i = 1; i <= 3; i++) AddPkt(s, 100 + i, 5000 + i, ch: "Hiking", hash: 61); // quiet
        AddPkt(s, 50, 1); // a normal sender in the busy conversation
        for (uint i = 1; i <= 500; i++) AddPkt(s, 7, 1000 + i); // flood from one node

        Assert.Equal(20, s.Overview().TotalPackets);
        Assert.Equal(3, s.Fetch(Hiking, null, null, 10, out _).Count);
        var fast = s.Fetch(Fast, null, null, 100, out _);
        Assert.Contains(fast, p => p.From == 50); // the flooder trims itself, not the normal sender
        Assert.Equal(17, fast.Count);
        Assert.Equal(1500u, fast[^1].Id);
    }

    [Fact]
    public void Full_RemovedPackets_CanBeStoredAgain()
    {
        var s = Create(2, Fast);
        AddPkt(s, 1, 1); AddPkt(s, 1, 2); AddPkt(s, 1, 3); // id 1 pushed out
        Assert.True(AddPkt(s, 1, 1));                       // its dedupe key was released (pushes out id 2)
        Assert.Equal(new uint[] { 3, 1 }, s.Fetch(Fast, null, null, 10, out _).Select(p => p.Id));
    }

    [Fact]
    public void Add_HandlesManyPacketsAndBucketsQuickly()
    {
        var channels = Enumerable.Range(0, 200).Select(i => ConversationId.Channel("C" + i, (byte)i)).ToArray();
        var s = Create(5_000, channels);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        uint id = 1;
        for (var round = 0; round < 150; round++)
            for (var c = 0; c < 200; c++)
                s.Add($"msh/US/2/e/C{c}/!g", HistoryEnvelope.Build((uint)(round % 7 + 1), id++, "C" + c, (byte)c), trusted: id % 3 != 0);
        Assert.Equal(5_000, s.Overview().TotalPackets);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"took {sw.Elapsed}");
    }

    [Fact]
    public void Add_IsThreadSafe()
    {
        var s = Create(500, Fast);
        Parallel.For(0, 8, t =>
        {
            for (uint i = 1; i <= 300; i++) AddPkt(s, (uint)t + 1, (uint)t * 1000 + i, trusted: i % 2 == 0);
        });
        Assert.Equal(500, s.Overview().TotalPackets);
        Assert.Equal(500, s.Fetch(Fast, null, null, 2000, out _).Count);
    }
}
