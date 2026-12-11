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
    public static byte[] Build(uint from, uint id, string channelId = "LongFast", byte channelHash = 8, uint to = 0xFFFFFFFF)
    {
        var packet = new List<byte>();
        packet.Add(0x0D); packet.AddRange(Fixed32(from));              // from = 1
        packet.Add(0x15); packet.AddRange(Fixed32(to));                // to = 2
        packet.Add(0x18); packet.AddRange(Varint(channelHash));        // channel = 3
        packet.Add(0x2A); packet.Add(4); packet.AddRange(new byte[4]); // encrypted = 5
        packet.Add(0x35); packet.AddRange(Fixed32(id));                // id = 6
        packet.Add(0x40); packet.AddRange(Varint(1));                  // rx_time-ish varint (field 8) to be skipped
        packet.Add(0x59); packet.AddRange(new byte[8]);                // a fixed64 (field 11) to be skipped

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
        var p = Assert.Single(s.Snapshot(Fast));
        Assert.False(p.Trusted);
        Assert.Equal(at, p.ReceivedUtc);
        Assert.Equal(7u, p.From);
        Assert.Equal(9u, p.Id);
        Assert.Equal(Fast, p.Conversation);
        Assert.Equal(Topic, p.Topic);
    }

    // ---- helpers ----

    private ConversationStore Filled(int n)
    {
        var s = Create(kept: Fast);
        for (uint i = 1; i <= n; i++) { AddPkt(s, 1, i); _time.Advance(TimeSpan.FromSeconds(1)); }
        return s; // packet i stored at start + (i-1) s
    }

    private DateTime T(int secondsFromStart) => _time.GetUtcNow().UtcDateTime.AddSeconds(secondsFromStart);

    // ---- status ----

    [Fact]
    public void Status_ReportsStoredAndKept()
    {
        var s = Filled(10);
        var st = s.Status(Fast);
        Assert.True(st.Stored);
        Assert.True(st.Kept);
        Assert.False(st.Mine);
        Assert.Null(st.Request);
        Assert.Equal(Fast.ToString(), st.Conversation);
    }

    [Fact]
    public void Status_NotKeptConversation_IsEmpty()
    {
        var st = Create(kept: Fast).Status(Hiking);
        Assert.False(st.Stored);
        Assert.False(st.Kept);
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
        Assert.True(s.Status(Fast).Kept); // purge does not unkeep

        AddPkt(s, 1, 3);
        Assert.True(s.Unkeep(Fast));
        Assert.False(s.Unkeep(Fast));
        Assert.Equal(3, changed.Count);
        Assert.Empty(s.Snapshot(Fast));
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
        var hiking = s.Snapshot(Hiking).Select(p => p.Id).ToArray();
        Assert.Equal(new uint[] { 4, 5 }, hiking);
        Assert.Equal(new uint[] { 1, 2, 6, 7 }, s.Snapshot(Fast).Select(p => p.Id));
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
        Assert.Equal(new uint[] { 2, 3, 4, 5, 8 }, s.Snapshot(Fast).Select(p => p.Id));
        Assert.Equal(2, s.Snapshot(Hiking).Count);
    }

    [Fact]
    public void Flooding_SenderAndBusyConversation_TrimThemselves_QuietOneKeepsItsPackets()
    {
        var s = Create(20, Fast, Hiking);
        for (uint i = 1; i <= 3; i++) AddPkt(s, 100 + i, 5000 + i, ch: "Hiking", hash: 61); // quiet
        AddPkt(s, 50, 1); // a normal sender in the busy conversation
        for (uint i = 1; i <= 500; i++) AddPkt(s, 7, 1000 + i); // flood from one node

        Assert.Equal(20, s.Overview().TotalPackets);
        Assert.Equal(3, s.Snapshot(Hiking).Count);
        var fast = s.Snapshot(Fast);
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
        Assert.Equal(new uint[] { 3, 1 }, s.Snapshot(Fast).Select(p => p.Id));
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
        Assert.Equal(500, s.Snapshot(Fast).Count);
    }

    // ---- snapshots ----

    private static bool IsSorted(IReadOnlyList<StoredPacket> list)
    {
        for (var i = 1; i < list.Count; i++)
            if (list[i].ReceivedUtc < list[i - 1].ReceivedUtc) return false;
        return true;
    }

    [Fact]
    public void Snapshot_SwappedStamps_StayOrderedByRelayTime()
    {
        var s = Create(kept: Fast);
        var t = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(AddPkt(s, 1, 1, at: t.AddSeconds(10)));  // the later stamp reaches the store first
        Assert.True(AddPkt(s, 2, 2, at: t.AddSeconds(5)));   // then the earlier one
        Assert.True(AddPkt(s, 3, 3, at: t.AddSeconds(20)));
        Assert.True(AddPkt(s, 4, 4, at: t.AddSeconds(7)));
        var snap = s.Snapshot(Fast);
        Assert.Equal(new uint[] { 2, 4, 1, 3 }, snap.Select(p => p.Id));
        Assert.True(IsSorted(snap));
        Assert.Equal(new uint[] { 2, 4, 1, 3 }, s.Snapshot(Fast).Select(p => p.Id));
    }

    [Fact]
    public void Snapshot_EqualTimes_KeepArrivalOrder_AndCanBeEvicted()
    {
        var s = Create(3, Fast);
        var t = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        for (uint i = 1; i <= 5; i++) Assert.True(AddPkt(s, 7, i, at: t));
        Assert.Equal(new uint[] { 3, 4, 5 }, s.Snapshot(Fast).Select(p => p.Id));
    }

    [Fact]
    public void Snapshot_IsEmptyWhenNothingStored()
    {
        var s = Create(kept: Fast);
        Assert.Empty(s.Snapshot(Fast));
        Assert.Empty(s.Snapshot(Hiking));
    }

    [Fact]
    public void Snapshot_TakenEarlier_IsUnchangedByLaterAddsEvictionsAndPurge()
    {
        var s = Create(4, Fast);
        var t = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        for (uint i = 1; i <= 4; i++) AddPkt(s, i, i, at: t.AddSeconds(i));
        var before = s.Snapshot(Fast);
        Assert.Equal(new uint[] { 1, 2, 3, 4 }, before.Select(p => p.Id));

        AddPkt(s, 9, 9, at: t.AddSeconds(2.5)); // evicts the oldest of the busiest sender, inserts in the middle
        AddPkt(s, 10, 10, at: t.AddSeconds(30));
        Assert.Equal(new uint[] { 1, 2, 3, 4 }, before.Select(p => p.Id)); // the old snapshot did not move
        Assert.Equal(4, s.Snapshot(Fast).Count);
        Assert.NotEqual(before.Select(p => p.Id), s.Snapshot(Fast).Select(p => p.Id));

        var later = s.Snapshot(Fast);
        s.Purge(Fast);
        Assert.Empty(s.Snapshot(Fast));
        Assert.Equal(4, later.Count);
        Assert.Equal(4, before.Count);
    }

    [Fact]
    public void Snapshot_EvictionKeepsListSortedAndConsistent()
    {
        var s = Create(50, Fast);
        var t = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        var rng = new Random(7);
        var times = Enumerable.Range(0, 400).OrderBy(_ => rng.Next()).ToArray(); // arrival order shuffled against relay time
        uint id = 1;
        foreach (var n in times)
        {
            AddPkt(s, (uint)(id % 5 + 1), id, trusted: id % 2 == 0, at: t.AddMilliseconds(n));
            id++;
        }
        var snap = s.Snapshot(Fast);
        Assert.Equal(50, snap.Count);
        Assert.True(IsSorted(snap));
        Assert.Equal(50, s.Overview().TotalPackets);
    }

    [Fact]
    public void StoredCount_SumsTheGivenConversations()
    {
        var s = Create(kept: [Fast, Hiking]);
        for (uint i = 1; i <= 3; i++) AddPkt(s, 1, i);
        for (uint i = 1; i <= 2; i++) AddPkt(s, 1, 100 + i, ch: "Hiking", hash: 61);
        var other = ConversationId.Channel("Other", 9);
        Assert.Equal(3, s.StoredCount([Fast]));
        Assert.Equal(5, s.StoredCount([Fast, Hiking, other]));
        Assert.Equal(0, s.StoredCount([other]));
        Assert.Equal(0, s.StoredCount([]));
        s.Purge(Fast);
        Assert.Equal(2, s.StoredCount([Fast, Hiking]));
    }

    [Fact]
    public async Task Snapshot_ParallelWritersAndReaders_ThrowNothing_AndEverySnapshotIsSorted()
    {
        var s = Create(300, Fast, Hiking);
        var t = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        var done = false;
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();

        var readers = Enumerable.Range(0, 3).Select(r => Task.Run(() =>
        {
            while (!Volatile.Read(ref done))
            {
                foreach (var id in new[] { Fast, Hiking })
                {
                    var snap = s.Snapshot(id);
                    if (!IsSorted(snap)) failures.Add("unsorted snapshot");
                    var count = snap.Count;
                    if (count > 0 && snap.Count != count) failures.Add("snapshot changed");
                    s.Status(id);
                    s.Snapshot(id);
                }
            }
        })).ToArray();

        var writers = Enumerable.Range(0, 4).Select(w => Task.Run(() =>
        {
            var rng = new Random(w);
            for (uint i = 1; i <= 1000; i++)
            {
                var ch = (w + i) % 2 == 0 ? "LongFast" : "Hiking";
                var hash = (byte)(ch == "LongFast" ? 8 : 61);
                var jitter = rng.Next(0, 5000); // arrival order is not time order
                AddPkt(s, (uint)w + 1, (uint)w * 100_000 + i, trusted: i % 3 != 0, ch: ch, hash: hash, at: t.AddMilliseconds(jitter));
            }
        })).ToArray();

        await Task.WhenAll(writers);
        Volatile.Write(ref done, true);
        await Task.WhenAll(readers);

        Assert.Empty(failures);
        Assert.Equal(300, s.StoredCount([Fast, Hiking]));
        Assert.Equal(300, s.Overview().TotalPackets);
        Assert.True(IsSorted(s.Snapshot(Fast)));
        Assert.True(IsSorted(s.Snapshot(Hiking)));
    }
}
