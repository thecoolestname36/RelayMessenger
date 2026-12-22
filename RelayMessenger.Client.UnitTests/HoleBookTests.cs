using Xunit;
using RelayMessenger.Client.Services.History;

namespace RelayMessenger.Client.UnitTests;

public class HoleBookTests
{
    private const string A = "ch:31:Alpha";
    private const string B = "ch:7:Beta";
    private const string C = "dm:!1:!2";
    private const long Epoch = 1_000;
    private const long Overlap = HoleBook.OverlapMs;

    private static HoleBook NewBook() => new("relay.example", "!node", "t");

    private static HoleState Hole(HoleBook b, string? id) => b.Holes.Single(h => h.Id == id);

    private static string Tag(StreamRequest s, string hole) => HoleTag.Format(s.StreamId, hole);

    /// <summary>First run, connect hole started by a stream: returns (book, stream, connect hole id).</summary>
    private static (HoleBook book, StreamRequest stream, string hole) Started(long asOf = 500_000, params string[] convs)
    {
        var b = NewBook();
        var r = b.Connect(Epoch, convs.Length == 0 ? new[] { A } : convs, asOf);
        var s = b.BuildStream();
        b.OnMarker(new StreamMarker(s.StreamId, r.ConnectHoleId, AsOfMs: asOf));
        return (b, s, r.ConnectHoleId!);
    }

    // ---- connect ----

    [Fact]
    public void FirstRun_OneHoleForEverything_FromTheEpoch_AndEveryConversationJoinsNow()
    {
        var b = NewBook();
        var r = b.Connect(Epoch, new[] { A, B }, 70_000);

        Assert.True(r.FirstRun);
        Assert.False(r.EpochChanged);
        var h = Hole(b, r.ConnectHoleId);
        Assert.Equal(Epoch - 1, h.FromMs);          // exclusive floor: a packet stamped at the epoch still counts
        Assert.Null(h.ToMs);                         // top is fixed later by the start marker
        Assert.Equal(new[] { A, B }, h.Conversations);
        Assert.Single(b.Holes);
        Assert.Equal(70_000, r.ReadMarkerMs);
        Assert.Equal(new[] { A, B }, r.Joined);
        Assert.Null(b.LastHeardMs);
        Assert.Equal(Epoch, b.EpochMs);
    }

    [Fact]
    public void Connect_WithNothingLoaded_OpensNoHole()
    {
        var b = NewBook();
        var r = b.Connect(Epoch, Array.Empty<string>(), 5_000);
        Assert.Null(r.ConnectHoleId);
        Assert.False(b.IsPending);
        Assert.Null(r.ReadMarkerMs);
    }

    [Fact]
    public void Connect_DuplicateConversations_AreListedOnce()
    {
        var b = NewBook();
        var r = b.Connect(Epoch, new[] { A, A, B }, 5_000);
        Assert.Equal(new[] { A, B }, Hole(b, r.ConnectHoleId).Conversations);
    }

    [Fact]
    public void StartMarker_FixesTheTop_AndOnAQuietMeshSetsLastHeard()
    {
        var b = NewBook();
        var r = b.Connect(Epoch, new[] { A }, 400_000);
        var s = b.BuildStream();

        Assert.Equal(MarkerOutcome.HoleStarted, b.OnMarker(new StreamMarker(s.StreamId, r.ConnectHoleId, AsOfMs: 500_000)));

        Assert.Equal(500_000, Hole(b, r.ConnectHoleId).ToMs);
        Assert.Equal(500_000, b.LastHeardMs);   // no live packet arrived, yet we are current up to asOf
    }

    [Fact]
    public void StartMarker_NeverMovesLastHeardBackwards()
    {
        var b = NewBook();
        var r = b.Connect(Epoch, new[] { A }, 400_000);
        b.Heard(600_000);
        var s = b.BuildStream();
        b.OnMarker(new StreamMarker(s.StreamId, r.ConnectHoleId, AsOfMs: 500_000));
        Assert.Equal(600_000, b.LastHeardMs);
    }

    [Fact]
    public void Heard_AdvancesButNeverGoesBackwards()
    {
        var b = NewBook();
        Assert.True(b.Heard(100));
        Assert.True(b.Heard(200));
        Assert.False(b.Heard(150));
        Assert.False(b.Heard(200));
        Assert.Equal(200, b.LastHeardMs);
    }

    [Fact]
    public void ReconnectAfterSeconds_ConnectHoleIsTheOverlapPlusTheGap()
    {
        var (b, s, first) = Started(500_000);
        b.OnMarker(new StreamMarker(s.StreamId, first, Done: true));
        b.Heard(505_000);

        var r = b.Connect(Epoch, new[] { A }, 509_000);

        Assert.False(r.FirstRun);
        var h = Hole(b, r.ConnectHoleId);
        Assert.Equal(505_000 - Overlap, h.FromMs);
        Assert.Null(h.ToMs);
        Assert.Single(b.Holes);
        Assert.Null(r.ReadMarkerMs);   // not a first run: nothing joins
        Assert.Empty(r.Joined);
    }

    [Fact]
    public void AwayForDays_OneHoleForTheWholeAbsence()
    {
        var (b, s, first) = Started(500_000);
        b.OnMarker(new StreamMarker(s.StreamId, first, Done: true));
        b.Heard(500_000);
        var days = 3L * 24 * 3600 * 1000;

        var r = b.Connect(Epoch, new[] { A }, 500_000 + days);

        Assert.Single(b.Holes);
        Assert.Equal(500_000 - Overlap, Hole(b, r.ConnectHoleId).FromMs);
    }

    [Fact]
    public void ConnectHole_NeverStartsBelowTheEpoch()
    {
        var b = NewBook();
        b.Connect(Epoch, new[] { A }, 10_000);
        b.Heard(Epoch + 5_000);   // less than 60 s after the epoch
        var r = b.Connect(Epoch, new[] { A }, 20_000);
        Assert.Equal(Epoch - 1, Hole(b, r.ConnectHoleId).FromMs);
    }

    [Fact]
    public void EachConnectOpensNewHoleIds_AndIdsStayUnique()
    {
        var b = NewBook();
        var ids = new List<string?> { b.Connect(Epoch, new[] { A }, 1).ConnectHoleId };
        for (var i = 0; i < 20; i++)
        {
            b.Heard(10_000_000L + i);
            ids.Add(b.Connect(Epoch, new[] { A }, 1).ConnectHoleId);
            ids.Add(b.Join(B + i, null, 1).HoleId);
        }
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    // ---- added while not connected, hidden pages, too many holes ----

    [Fact]
    public void AddedWhileNotConnected_GetsOneHoleUpToTheConnectHole_FromItsStart()
    {
        var (b, s, first) = Started(500_000);
        b.OnMarker(new StreamMarker(s.StreamId, first, Done: true));

        var r = b.Connect(Epoch, new[] { A, B, C }, 600_000, id => id == C ? 590_000 : null); // C loads only from after that

        var cf = 500_000 - Overlap;
        Assert.Equal(new[] { B, C }, r.Joined);
        Assert.Equal(600_000, r.ReadMarkerMs);
        Assert.Equal(new[] { A, B, C }, Hole(b, r.ConnectHoleId).Conversations);
        var older = b.Holes.Single(h => h.Id != r.ConnectHoleId);
        Assert.Equal((Epoch - 1, (long?)cf), (older.FromMs, older.ToMs));
        Assert.Equal(new[] { B }, older.Conversations);
    }

    [Fact]
    public void OneThatLeft_JoinsAgain_WhenItComesBack_AlsoAcrossAReload()
    {
        var (b, _, _) = Started(500_000, A, B);
        b.Leave(B);
        b = HoleBook.RestoreJson(b.ToJson(), b.Relay, b.Node);
        Assert.Equal(new[] { B }, b.Connect(Epoch, new[] { A, B }, 600_000).Joined);
        b.Connect(Epoch, new[] { A }, 700_000);
        Assert.Equal(new[] { B }, b.Connect(Epoch, new[] { A, B }, 800_000).Joined);
    }

    [Fact]
    public void AHoleThatWaited_EndsWhereLivePacketsTookOver()
    {
        var b = NewBook();
        var r = b.Connect(Epoch, new[] { A }, 100_000);
        b.CloseStaleTops(100_000 + Overlap);
        Assert.Null(Hole(b, r.ConnectHoleId).ToMs); // shown soon after: the relay fixes the top
        b.CloseStaleTops(9_000_000);
        Assert.Equal(100_000 + Overlap, Hole(b, r.ConnectHoleId).ToMs);
    }

    [Fact]
    public void AHoleThatNeverStreamed_EndsWhereLivePacketsTookOver_OnTheNextConnectToo()
    {
        var b = NewBook();
        var first = b.Connect(Epoch, new[] { A }, 100_000).ConnectHoleId;
        b.Heard(9_000_000);
        b = HoleBook.RestoreJson(b.ToJson(), b.Relay, b.Node);
        b.Connect(Epoch, new[] { A }, 9_100_000);
        Assert.Equal(100_000 + Overlap, Hole(b, first).ToMs);
    }

    [Fact]
    public void ManyConnectsWithoutAStream_KeepABoundedListOfHoles_ThatStillCoversEverythingMissing()
    {
        var b = NewBook();
        const long step = 1_000_000;
        for (var i = 1; i <= 100; i++)
        {
            b.Connect(Epoch, new[] { A, B }, i * step);
            b.Heard(i * step + 500_000); // connected for half of the time
        }
        Assert.True(b.Holes.Count <= HoleBook.MaxHoles + 1);
        for (var i = 2; i <= 100; i++)
        {
            var missing = i * step - 100_000; // while disconnected
            Assert.Contains(b.Holes, h => h.FromMs < missing && (h.ToMs ?? long.MaxValue) >= missing && h.Conversations.Length == 2);
        }
    }

    // ---- relay restarts ----

    [Fact]
    public void RelayRestarted_NewerEpoch_SavedHolesBelowItAreGone_ConnectHoleStartsAtIt()
    {
        var (b, s, first) = Started(500_000);
        b.Heard(500_000);
        b.OnPacketHandled(Tag(s, first), 400_000);       // hole (999, 399_999]
        Assert.Equal(399_999, Hole(b, first).ToMs);

        var r = b.Connect(900_000, new[] { A }, 910_000);   // restarted at 900_000, everything older is gone

        Assert.True(r.EpochChanged);
        Assert.False(r.ClockWentBack);
        Assert.Single(b.Holes);
        var h = Hole(b, r.ConnectHoleId);
        Assert.Equal(900_000 - 1, h.FromMs);
        Assert.Equal(900_000, b.EpochMs);
    }

    [Fact]
    public void SavedHole_IsClippedToTheEpoch_WhenItReachesBelowIt()
    {
        // A saved hole (0, 5000] (made by a join before any epoch was known), same relay process, epoch 2000.
        var snap = new HoleBookSnapshot("relay.example", "!node", 2_000, 10_000_000,
            3, new[] { new HoleState("h1", 0, 5_000, new[] { A }) });
        var b = HoleBook.Restore(snap, "relay.example", "!node", "t");

        b.Connect(2_000, new[] { A }, 11_000);

        var old = b.Holes.Single(h => h.Id == "h1");
        Assert.Equal(1_999, old.FromMs);
        Assert.Equal(5_000, old.ToMs);
    }

    [Fact]
    public void SavedHole_WhollyBelowTheEpoch_IsDropped()
    {
        var snap = new HoleBookSnapshot("relay.example", "!node", 2_000, 10_000_000,
            3, new[] { new HoleState("h1", 0, 1_500, new[] { A }) });
        var b = HoleBook.Restore(snap, "relay.example", "!node", "t");
        b.Connect(2_000, new[] { A }, 11_000);
        Assert.DoesNotContain(b.Holes, h => h.Id == "h1");
    }

    [Fact]
    public void RelayClockWentBack_LastHeardResetsToTheEpoch_AndEverythingRestreamsFromIt()
    {
        var (b, s, first) = Started(500_000);
        b.Heard(800_000);
        b.OnPacketHandled(Tag(s, first), 450_000);

        var r = b.Connect(300_000, new[] { A }, 310_000);   // new epoch is before what we heard

        Assert.True(r.EpochChanged);
        Assert.True(r.ClockWentBack);
        Assert.Equal(300_000, b.LastHeardMs);
        Assert.Single(b.Holes);   // the old hole lies in the old timeline and is subsumed by the connect hole
        Assert.Equal(300_000 - 1, Hole(b, r.ConnectHoleId).FromMs);
    }

    [Fact]
    public void SameEpoch_LastHeardIsNotReset()
    {
        var (b, _, _) = Started(500_000);
        b.Heard(800_000);
        var r = b.Connect(Epoch, new[] { A }, 810_000);
        Assert.False(r.ClockWentBack);
        Assert.Equal(800_000, b.LastHeardMs);
    }

    [Fact]
    public void Connect_DropsConversationsThatAreNoLongerLoaded()
    {
        var b = NewBook();
        b.Connect(Epoch, new[] { A, B }, 10_000);
        b.Heard(1_000_000);
        var s = b.BuildStream();
        b.OnMarker(new StreamMarker(s.StreamId, b.Holes[0].Id, AsOfMs: 900_000));

        b.Connect(Epoch, new[] { B }, 1_010_000);   // A was removed while the page was closed

        Assert.False(b.HasHole(A));
        Assert.True(b.HasHole(B));
        Assert.All(b.Holes, h => Assert.DoesNotContain(A, h.Conversations));
    }

    [Fact]
    public void OpenTopHoles_AreEndedAtTheConnectHole_SoNothingStreamsTwice()
    {
        var (b, _, first) = Started(500_000);
        b.Heard(500_000);
        // A join hole whose stream never started: open top.
        var j = b.Join(B, 100_000, 505_000);
        // A join hole lying wholly above the connect hole's start: subsumed.
        var k = b.Join(C, 480_000, 505_000);

        var r = b.Connect(Epoch, new[] { A, B, C }, 600_000);

        var cf = 500_000 - Overlap;
        Assert.Equal(cf, Hole(b, r.ConnectHoleId).FromMs);
        Assert.Equal(cf, Hole(b, j.HoleId).ToMs);
        Assert.DoesNotContain(b.Holes, h => h.Id == k.HoleId);
        Assert.Equal(500_000, Hole(b, first).ToMs);   // a fixed top stays as saved (at most the 60 s overlap repeats)
    }

    [Fact]
    public void FixedTopHole_StaysAsSaved_EvenWhenItOverlapsTheConnectHole()
    {
        var (b, s, hole) = Started(500_000);
        b.OnPacketHandled(Tag(s, hole), 480_000);
        b.Heard(500_000);

        b.Connect(Epoch, new[] { A }, 510_000);

        Assert.Equal(479_999, Hole(b, hole).ToMs);
        Assert.Equal(Epoch - 1, Hole(b, hole).FromMs);
    }

    // ---- progress ----

    [Fact]
    public void HandledPacket_MovesTheTopDown_ExclusiveOfThePacket()
    {
        var (b, s, hole) = Started(500_000);

        Assert.Equal(PacketOutcome.Moved, b.OnPacketHandled(Tag(s, hole), 499_000));
        Assert.Equal(498_999, Hole(b, hole).ToMs);   // (999, 498_999]: the handled packet itself is not in the hole

        Assert.Equal(PacketOutcome.Moved, b.OnPacketHandled(Tag(s, hole), 400_000));
        Assert.Equal(399_999, Hole(b, hole).ToMs);
        Assert.Equal(Epoch - 1, Hole(b, hole).FromMs);
    }

    [Fact]
    public void HandledPacket_NeverMovesTheTopUp()
    {
        var (b, s, hole) = Started(500_000);
        b.OnPacketHandled(Tag(s, hole), 400_000);

        Assert.Equal(PacketOutcome.Ignored, b.OnPacketHandled(Tag(s, hole), 450_000));
        Assert.Equal(PacketOutcome.Ignored, b.OnPacketHandled(Tag(s, hole), 400_000));   // a repeat
        Assert.Equal(399_999, Hole(b, hole).ToMs);
    }

    [Fact]
    public void HandledPacket_OfAnOpenTopHole_FixesTheTopBelowIt()
    {
        var b = NewBook();
        var r = b.Connect(Epoch, new[] { A }, 10_000);
        var s = b.BuildStream();   // start marker lost
        b.OnPacketHandled(Tag(s, r.ConnectHoleId!), 7_000);
        Assert.Equal(6_999, Hole(b, r.ConnectHoleId).ToMs);
    }

    [Fact]
    public void HandledPacket_AtTheBottom_EmptiesAndRemovesTheHole()
    {
        var (b, s, hole) = Started(500_000);
        Assert.Equal(PacketOutcome.HoleClosed, b.OnPacketHandled(Tag(s, hole), Epoch));   // (999, 999] is empty
        Assert.False(b.IsPending);
    }

    [Fact]
    public void PacketsMoveOnlyTheirOwnHole()
    {
        var b = NewBook();
        var r = b.Connect(Epoch, new[] { A }, 10_000);
        var j = b.Join(B, null, 10_000);
        var s = b.BuildStream();
        b.OnMarker(new StreamMarker(s.StreamId, r.ConnectHoleId, AsOfMs: 500_000));
        b.OnMarker(new StreamMarker(s.StreamId, j.HoleId, AsOfMs: 500_000));

        b.OnPacketHandled(Tag(s, j.HoleId!), 300_000);

        Assert.Equal(299_999, Hole(b, j.HoleId).ToMs);
        Assert.Equal(500_000, Hole(b, r.ConnectHoleId).ToMs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nocolon")]
    [InlineData("t1:nope")]      // unknown hole
    [InlineData("other:h1")]     // another stream
    public void PacketsWithoutAMatchingTag_AreIgnored(string? tag)
    {
        var (b, _, hole) = Started(500_000);
        Assert.Equal(PacketOutcome.Ignored, b.OnPacketHandled(tag, 300_000));
        Assert.Equal(500_000, Hole(b, hole).ToMs);
    }

    [Fact]
    public void PacketWithoutRelayTime_IsIgnored()
    {
        var (b, s, hole) = Started(500_000);
        Assert.Equal(PacketOutcome.Ignored, b.OnPacketHandled(Tag(s, hole), null));
        Assert.Equal(500_000, Hole(b, hole).ToMs);
    }

    [Fact]
    public void DoneMarker_ClosesTheHole()
    {
        var (b, s, hole) = Started(500_000);
        Assert.Equal(MarkerOutcome.HoleClosed, b.OnMarker(new StreamMarker(s.StreamId, hole, Done: true)));
        Assert.False(b.IsPending);
        Assert.False(b.HasHole(A));
    }

    [Fact]
    public void StartMarker_AtOrBelowTheBottom_DropsTheEmptyHole()
    {
        var b = NewBook();
        var r = b.Connect(Epoch, new[] { A }, 10_000);
        var s = b.BuildStream();
        b.OnMarker(new StreamMarker(s.StreamId, r.ConnectHoleId, AsOfMs: Epoch - 1));
        Assert.False(b.IsPending);
    }

    [Fact]
    public void StartMarker_OfAHoleWithAFixedTop_KeepsItsTop()
    {
        var (b, s0, hole) = Started(500_000);
        b.OnPacketHandled(Tag(s0, hole), 400_000);
        b.Heard(500_000);
        var r = b.Connect(Epoch, new[] { A }, 510_000);
        var s = b.BuildStream();

        b.OnMarker(new StreamMarker(s.StreamId, hole, AsOfMs: 399_999));
        Assert.Equal(399_999, Hole(b, hole).ToMs);
        Assert.NotNull(r.ConnectHoleId);
    }

    // ---- interrupted, replaced, ended ----

    [Fact]
    public void StreamInterrupted_ThenResumedExactlyAtTheSavedTop()
    {
        var (b, s, hole) = Started(500_000);
        b.OnPacketHandled(Tag(s, hole), 480_000);
        b.OnPacketHandled(Tag(s, hole), 470_000);   // handled down to 470_000; the disconnect loses what was in flight
        b.Heard(500_000);

        // Page closed: save, reload, restore.
        var restored = HoleBook.RestoreJson(b.ToJson(), "relay.example", "!node", "u");
        var r = restored.Connect(Epoch, new[] { A }, 520_000);
        var resumed = restored.BuildStream();

        Assert.Equal(2, resumed.Holes.Length);
        Assert.Equal(r.ConnectHoleId, resumed.Holes[0].Id);              // time away first (open top)
        Assert.Equal(500_000 - Overlap, resumed.Holes[0].After);
        Assert.Null(resumed.Holes[0].Before);
        Assert.Equal(hole, resumed.Holes[1].Id);
        Assert.Equal(Epoch - 1, resumed.Holes[1].After);
        Assert.Equal(469_999, resumed.Holes[1].Before);                   // exactly below the oldest handled packet
    }

    [Fact]
    public void ReplacedStream_StaleMarkersAndPacketsAreIgnored_ForBookkeeping()
    {
        var b = NewBook();
        var r = b.Connect(Epoch, new[] { A }, 10_000);
        var s1 = b.BuildStream();
        b.OnMarker(new StreamMarker(s1.StreamId, r.ConnectHoleId, AsOfMs: 500_000));
        b.OnPacketHandled(Tag(s1, r.ConnectHoleId!), 450_000);

        var j = b.Join(B, null, 20_000);
        var s2 = b.BuildStream();   // replaces s1
        Assert.NotEqual(s1.StreamId, s2.StreamId);

        // What s1 still had queued, and its end marker, arrive now.
        Assert.Equal(PacketOutcome.Ignored, b.OnPacketHandled(Tag(s1, r.ConnectHoleId!), 300_000));
        Assert.Equal(MarkerOutcome.Ignored, b.OnMarker(new StreamMarker(s1.StreamId, r.ConnectHoleId, Done: true)));
        Assert.Equal(449_999, Hole(b, r.ConnectHoleId).ToMs);   // not moved, not closed

        // The new stream books normally, including for the same hole.
        Assert.Equal(PacketOutcome.Moved, b.OnPacketHandled(Tag(s2, r.ConnectHoleId!), 400_000));
        Assert.Equal(399_999, Hole(b, r.ConnectHoleId).ToMs);
        Assert.Equal(MarkerOutcome.HoleStarted, b.OnMarker(new StreamMarker(s2.StreamId, j.HoleId, AsOfMs: 600_000)));
    }

    [Fact]
    public void StaleStreamStartMarker_DoesNotSetLastHeardOrTheTop()
    {
        var b = NewBook();
        var r = b.Connect(Epoch, new[] { A }, 10_000);
        var s1 = b.BuildStream();
        b.BuildStream();
        b.OnMarker(new StreamMarker(s1.StreamId, r.ConnectHoleId, AsOfMs: 500_000));
        Assert.Null(b.LastHeardMs);
        Assert.Null(Hole(b, r.ConnectHoleId).ToMs);
    }

    [Fact]
    public void Stop_MakesTheOldStreamStale()
    {
        var (b, s, hole) = Started(500_000);
        var stop = b.Stop();
        Assert.Empty(stop.Holes);
        Assert.NotEqual(s.StreamId, stop.StreamId);
        Assert.Equal(PacketOutcome.Ignored, b.OnPacketHandled(Tag(s, hole), 300_000));
        Assert.Equal(500_000, Hole(b, hole).ToMs);
    }

    [Fact]
    public void MarkerBeforeAnyStream_OrForAnUnknownHole_IsIgnored()
    {
        var b = NewBook();
        b.Connect(Epoch, new[] { A }, 10_000);
        Assert.Equal(MarkerOutcome.Ignored, b.OnMarker(new StreamMarker("t1", "h1", AsOfMs: 5)));
        var s = b.BuildStream();
        Assert.Equal(MarkerOutcome.Ignored, b.OnMarker(new StreamMarker(s.StreamId, "nope", AsOfMs: 5)));
        Assert.Equal(MarkerOutcome.Ignored, b.OnMarker(new StreamMarker(s.StreamId, "nope", Done: true)));
    }

    [Fact]
    public void ConnectForgetsThePreviousStream()
    {
        var (b, s, hole) = Started(500_000);
        b.Connect(Epoch, new[] { A }, 510_000);
        Assert.Equal(PacketOutcome.Ignored, b.OnPacketHandled(Tag(s, hole), 300_000));
    }

    // ---- joining and leaving ----

    [Fact]
    public void Join_MakesAHoleForJustThatConversation_FromItsFromMsToNow()
    {
        var (b, _, _) = Started(500_000);
        var j = b.Join(B, 123_456, 600_000);

        var h = Hole(b, j.HoleId);
        Assert.Equal(123_456, h.FromMs);
        Assert.Null(h.ToMs);
        Assert.Equal(new[] { B }, h.Conversations);
        Assert.Equal(600_000, j.ReadMarkerMs);   // history arrives already read
    }

    [Fact]
    public void Join_WithoutFromMs_StartsAtTheBeginning_ButNeverBelowTheEpoch()
    {
        var (b, _, _) = Started(500_000);
        var j = b.Join(B, null, 600_000);
        Assert.Equal(Epoch - 1, Hole(b, j.HoleId).FromMs);
    }

    [Fact]
    public void Join_ConversationsOfOtherHolesAreNotShared()
    {
        var (b, _, hole) = Started(500_000);
        var j = b.Join(B, null, 600_000);
        Assert.Equal(new[] { A }, Hole(b, hole).Conversations);
        Assert.NotEqual(hole, j.HoleId);
    }

    [Fact]
    public void SwitchTurnedOnWhileConnected_FromMsIsNow_GivesNoHole_ButStillAReadMarker()
    {
        var (b, _, _) = Started(500_000);
        var before = b.Holes.Count;

        var j = b.Join(B, 600_000, 600_000);

        Assert.Null(j.HoleId);
        Assert.Equal(600_000, j.ReadMarkerMs);
        Assert.Equal(before, b.Holes.Count);
        Assert.False(b.HasHole(B));
    }

    [Fact]
    public void JoinWhileStreaming_NewStreamPutsTheJoinHoleFirst()
    {
        var b = NewBook();
        var r = b.Connect(Epoch, new[] { A }, 10_000);
        var s1 = b.BuildStream();
        b.OnMarker(new StreamMarker(s1.StreamId, r.ConnectHoleId, AsOfMs: 500_000));
        b.OnPacketHandled(Tag(s1, r.ConnectHoleId!), 450_000);

        var j = b.Join(B, null, 600_000);
        var s2 = b.BuildStream();

        Assert.Equal(new[] { j.HoleId, r.ConnectHoleId }, s2.Holes.Select(h => h.Id).ToArray());
        Assert.Equal(449_999, s2.Holes[1].Before);   // the running hole continues from its saved top
    }

    [Fact]
    public void Leave_RemovesTheConversationFromEveryHole_AndDropsEmptyOnes()
    {
        var b = NewBook();
        var r = b.Connect(Epoch, new[] { A, B }, 10_000);
        var j = b.Join(A, null, 20_000);
        var k = b.Join(C, null, 20_000);

        Assert.True(b.Leave(A));

        Assert.False(b.HasHole(A));
        Assert.Equal(new[] { B }, Hole(b, r.ConnectHoleId).Conversations);
        Assert.DoesNotContain(b.Holes, h => h.Id == j.HoleId);   // was only A
        Assert.True(b.HasHole(C));
        Assert.NotNull(k.HoleId);
        Assert.False(b.Leave(A));
    }

    [Fact]
    public void LeaveOfTheLastConversation_LeavesNothingPending()
    {
        var (b, _, _) = Started(500_000);
        b.Leave(A);
        Assert.False(b.IsPending);
    }

    [Fact]
    public void LeftConversation_PacketsOfItsDroppedHole_AreIgnored()
    {
        var (b, s, hole) = Started(500_000);
        b.Leave(A);
        Assert.Equal(PacketOutcome.Ignored, b.OnPacketHandled(Tag(s, hole), 400_000));
        Assert.Equal(MarkerOutcome.Ignored, b.OnMarker(new StreamMarker(s.StreamId, hole, Done: true)));
    }

    [Fact]
    public void KeyChange_LeaveThenJoinFresh_IsANewConversationWithItsOwnHole()
    {
        var (b, _, _) = Started(500_000);
        b.Leave(A);
        var j = b.Join("ch:99:Alpha", null, 700_000);
        Assert.True(b.HasHole("ch:99:Alpha"));
        Assert.False(b.HasHole(A));
        Assert.Equal(700_000, j.ReadMarkerMs);
    }

    // ---- priority ----

    [Fact]
    public void Priority_ArchiveScrollFirst_ThenNewestTopFirst()
    {
        var b = NewBook();
        var r = b.Connect(Epoch, new[] { A, B }, 10_000);
        var s0 = b.BuildStream();
        b.OnMarker(new StreamMarker(s0.StreamId, r.ConnectHoleId, AsOfMs: 500_000));
        b.Heard(500_000);

        var r2 = b.Connect(Epoch, new[] { A, B }, 10_000);   // the old connect hole keeps its fixed top, the new one is open
        var j = b.Join(C, null, 600_000);

        var s = b.BuildStream(new ArchiveScroll(A, 123_456));

        Assert.Equal(4, s.Holes.Length);
        Assert.Equal(new[] { A }, s.Holes[0].Conversations);
        Assert.Equal(0, s.Holes[0].After);
        Assert.Equal(123_455, s.Holes[0].Before);              // below the relay time, exclusive
        Assert.DoesNotContain(s.Holes[0].Id, b.Holes.Select(h => h.Id));
        Assert.Equal(j.HoleId, s.Holes[1].Id);                  // open top, newest created
        Assert.Equal(r2.ConnectHoleId, s.Holes[2].Id);          // open top, older
        Assert.Equal(r.ConnectHoleId, s.Holes[3].Id);           // fixed top 500_000
    }

    [Fact]
    public void Priority_FixedTopsSortNewestFirst()
    {
        var b = NewBook();
        var r = b.Connect(Epoch, new[] { A }, 10_000);
        var j1 = b.Join(B, null, 10_000);
        var j2 = b.Join(C, null, 10_000);
        var s = b.BuildStream();
        b.OnMarker(new StreamMarker(s.StreamId, r.ConnectHoleId, AsOfMs: 300_000));
        b.OnMarker(new StreamMarker(s.StreamId, j1.HoleId, AsOfMs: 900_000));
        b.OnMarker(new StreamMarker(s.StreamId, j2.HoleId, AsOfMs: 600_000));

        var next = b.BuildStream();

        Assert.Equal(new[] { j1.HoleId, j2.HoleId, r.ConnectHoleId }, next.Holes.Select(h => h.Id).ToArray());
    }

    [Fact]
    public void ArchiveScroll_IsNotABookHole_AndItsMarkersAndPacketsAreIgnored()
    {
        var (b, _, _) = Started(500_000);
        var s = b.BuildStream(new ArchiveScroll(A, 200_000));
        var scrollId = s.Holes[0].Id;

        Assert.Equal(MarkerOutcome.Ignored, b.OnMarker(new StreamMarker(s.StreamId, scrollId, AsOfMs: 199_999)));
        Assert.Equal(PacketOutcome.Ignored, b.OnPacketHandled(Tag(s, scrollId), 150_000));
        Assert.Equal(MarkerOutcome.Ignored, b.OnMarker(new StreamMarker(s.StreamId, scrollId, Done: true)));
        Assert.Single(b.Holes);
    }

    [Fact]
    public void BuildStream_EveryTimeANewStreamId_ContainingNoColon()
    {
        var (b, _, _) = Started(500_000);
        var ids = Enumerable.Range(0, 5).Select(_ => b.BuildStream().StreamId).ToList();
        Assert.Equal(5, ids.Distinct().Count());
        Assert.All(ids, id => Assert.DoesNotContain(':', id));
    }

    [Fact]
    public void RandomStreamPrefix_DiffersBetweenInstances()
    {
        var a = new HoleBook("r", "n").BuildStream().StreamId;
        var b = new HoleBook("r", "n").BuildStream().StreamId;
        Assert.NotEqual(a, b);
        Assert.DoesNotContain(':', a);
    }

    [Fact]
    public void StreamSpecs_MirrorTheHoles()
    {
        var (b, _, hole) = Started(500_000, A, B);
        var spec = b.BuildStream().Holes.Single();
        Assert.Equal(hole, spec.Id);
        Assert.Equal(Epoch - 1, spec.After);
        Assert.Equal(500_000, spec.Before);
        Assert.Equal(new[] { A, B }, spec.Conversations);
    }

    // ---- queries ----

    [Fact]
    public void Queries_HasHoleAndIsPending()
    {
        var b = NewBook();
        Assert.False(b.IsPending);
        var r = b.Connect(Epoch, new[] { A }, 10_000);
        Assert.True(b.IsPending);
        Assert.True(b.HasHole(A));
        Assert.False(b.HasHole(B));
        var s = b.BuildStream();
        b.OnMarker(new StreamMarker(s.StreamId, r.ConnectHoleId, Done: true));
        Assert.False(b.IsPending);
        Assert.False(b.HasHole(A));
    }

    // ---- persistence ----

    [Fact]
    public void Json_RoundTripsEverything()
    {
        var (b, s, hole) = Started(500_000, A, B);
        b.Heard(520_000);
        b.OnPacketHandled(Tag(s, hole), 480_000);
        b.Join(C, 77, 600_000);

        var json = b.ToJson();
        var r = HoleBook.RestoreJson(json, "relay.example", "!node", "x");

        Assert.Equal(Epoch, r.EpochMs);
        Assert.Equal(520_000, r.LastHeardMs);
        Assert.Equal(b.Holes.Count, r.Holes.Count);
        for (var i = 0; i < b.Holes.Count; i++)
        {
            Assert.Equal(b.Holes[i].Id, r.Holes[i].Id);
            Assert.Equal(b.Holes[i].FromMs, r.Holes[i].FromMs);
            Assert.Equal(b.Holes[i].ToMs, r.Holes[i].ToMs);
            Assert.Equal(b.Holes[i].Conversations, r.Holes[i].Conversations);
        }
    }

    [Fact]
    public void Restore_KeepsHoleIdsUnique_AfterwardsToo()
    {
        var b = NewBook();
        b.Connect(Epoch, new[] { A }, 1);
        b.Join(B, null, 1);
        var r = HoleBook.Restore(b.Snapshot(), "relay.example", "!node", "x");
        var n1 = r.Join(C, null, 5).HoleId;
        var n2 = r.Connect(Epoch, new[] { A, B, C }, 5).ConnectHoleId;
        var all = r.Holes.Select(h => h.Id).ToList();
        Assert.Equal(all.Count, all.Distinct().Count());
        Assert.DoesNotContain(n1, b.Holes.Select(h => h.Id));
        Assert.NotNull(n2);
    }

    [Fact]
    public void Restore_AnotherRelay_OrAnotherNode_StartsFresh()
    {
        var (b, _, _) = Started(500_000);
        b.Heard(500_000);
        var snap = b.Snapshot();

        foreach (var fresh in new[] { HoleBook.Restore(snap, "other.example", "!node"), HoleBook.Restore(snap, "relay.example", "!other") })
        {
            Assert.Null(fresh.LastHeardMs);
            Assert.Null(fresh.EpochMs);
            Assert.False(fresh.IsPending);
            Assert.True(fresh.Connect(Epoch, new[] { A }, 5).FirstRun);
        }
        Assert.NotNull(HoleBook.Restore(snap, "relay.example", "!node").LastHeardMs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"Relay\":1}")]
    public void RestoreJson_MissingOrUnreadable_StartsFresh(string? json)
    {
        var b = HoleBook.RestoreJson(json, "relay.example", "!node");
        Assert.Null(b.LastHeardMs);
        Assert.False(b.IsPending);
    }

    [Fact]
    public void Restore_DamagedHoles_StartFresh()
    {
        var good = new HoleState("h1", 1, 10, new[] { A });
        foreach (var holes in new[]
                 {
                     new[] { good, good },                                              // duplicate ids
                     new[] { new HoleState("h:1", 1, 10, new[] { A }) },                // colon
                     new[] { new HoleState("h1", 1, 10, Array.Empty<string>()) },       // no conversations
                     new[] { new HoleState("h1", 10, 5, new[] { A }) },                 // empty range
                 })
        {
            var snap = new HoleBookSnapshot("relay.example", "!node", Epoch, 99, 5, holes);
            var b = HoleBook.Restore(snap, "relay.example", "!node");
            Assert.Null(b.LastHeardMs);
            Assert.False(b.IsPending);
        }
    }

    [Fact]
    public void FirstRun_LastHeardStaysNullUntilSomethingIsHeard_SoARepeatedConnectIsStillAFirstRun()
    {
        var b = NewBook();
        b.Connect(Epoch, new[] { A }, 10_000);
        var again = b.Connect(Epoch, new[] { A }, 20_000);
        Assert.True(again.FirstRun);
        Assert.Single(b.Holes);   // the older connect hole was cut away entirely
    }

    // ---- more conversations than one page request may name ----

    private static string[] Many(int n) => Enumerable.Range(0, n).Select(i => $"ch:1:C{i}").ToArray();

    [Fact]
    public void MoreConversationsThanAPageMayName_AreSplitOverHoles_WithNoneMissing()
    {
        var all = Many(HoleBook.MaxConversations + 5);
        var b = NewBook();
        b.Connect(Epoch, all, 10_000);
        var s = b.BuildStream();
        Assert.Equal(2, s.Holes.Length);
        Assert.All(s.Holes, h => Assert.InRange(h.Conversations.Length, 1, HoleBook.MaxConversations));
        Assert.Equal(all.Order(), s.Holes.SelectMany(h => h.Conversations).Order());
        Assert.All(s.Holes, h => Assert.Equal(Epoch - 1, h.After));
    }

    [Fact]
    public void ReconnectingManyTimes_NeverMergesHolesPastWhatAPageMayName()
    {
        var all = Many(HoleBook.MaxConversations + 5);
        var b = NewBook();
        for (var i = 1; i <= 3 * HoleBook.MaxHoles; i++)
        {
            b.Connect(Epoch, all, i * 1_000_000L);
            b.Heard(i * 1_000_000L + 500_000);
        }
        Assert.All(b.Holes, h => Assert.InRange(h.Conversations.Length, 1, HoleBook.MaxConversations));
        Assert.InRange(b.Holes.Count, 1, HoleBook.MaxHoles + 2); // the two connect holes on top of what is kept
        Assert.All(all, c => Assert.Contains(b.Holes, h => h.FromMs == Epoch - 1 && h.Conversations.Contains(c)));
    }

    [Fact]
    public void EverythingMissing_IsAlsoSplit()
    {
        var all = Many(HoleBook.MaxConversations + 5);
        var b = NewBook();
        b.Connect(Epoch, all, 10_000);
        b.Heard(500_000);
        var holes = b.SnapshotWithAllMissing().Holes;
        Assert.Equal(2, holes.Length);
        Assert.Equal(2, holes.Select(h => h.Id).Distinct().Count());
        Assert.Equal(all.Order(), holes.SelectMany(h => h.Conversations).Order());
    }

    [Fact]
    public void HaveUpTo_IsNullUntilSomethingWasHeard()
    {
        var b = NewBook();
        b.Connect(Epoch, new[] { A }, 70_000);
        Assert.Null(b.HaveUpTo(A));
    }

    [Fact]
    public void HaveUpTo_IsTheLowestHoleBottomOfTheConversation()
    {
        var b = NewBook();
        b.Heard(600_000);
        var r = b.Connect(Epoch, new[] { A, B }, 700_000);
        var connectHole = Hole(b, r.ConnectHoleId);
        Assert.Equal(connectHole.FromMs, b.HaveUpTo(A));
        Assert.Equal(connectHole.FromMs, b.HaveUpTo(B));
        Assert.True(connectHole.FromMs < 600_000);
    }

    [Fact]
    public void HaveUpTo_WithoutAHole_IsLastHeard()
    {
        var (b, s, hole) = Started(500_000, A, B);
        b.OnMarker(new StreamMarker(s.StreamId, hole, Done: true));
        b.Heard(505_000);
        Assert.Equal(505_000, b.HaveUpTo(A));
        Assert.Equal(505_000, b.HaveUpTo("dm:unknown"));
    }
}
