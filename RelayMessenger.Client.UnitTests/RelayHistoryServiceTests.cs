using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class RelayHistoryServiceTests
{
    private readonly Mock<IMqttService> _mqtt = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly Dictionary<string, string> _store = new();
    private readonly MeshIdentityService _identity;
    private readonly ChannelService _channels;
    private readonly List<RelayRequest> _requests = new();
    private Func<RelayRequest, RelayResponse?> _responder = r => new RelayResponse { Op = r.Op };
    private IEnumerable<uint> _peers = [];
    private string _access = RelayAccess.Anonymous;

    public RelayHistoryServiceTests()
    {
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => _store.GetValueOrDefault(k));
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { _store[k] = v; return Task.CompletedTask; });
        _identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        _channels = new ChannelService(_storage.Object, NullLogger<ChannelService>.Instance);
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        _mqtt.SetupGet(m => m.RelayAccess).Returns(() => _access);
        _mqtt.Setup(m => m.SendRelayRequestAsync(It.IsAny<RelayRequest>(), It.IsAny<CancellationToken>()))
            .Returns((RelayRequest r, CancellationToken _) =>
            {
                _requests.Add(r);
                if (_responder(r) is { } resp) _mqtt.Raise(m => m.RelayResponseReceived += null, resp with { Id = r.Id });
                return Task.CompletedTask;
            });
    }

    private async Task<RelayHistoryService> CreateAsync()
    {
        await _identity.GetAsync();
        _mqtt.SetupGet(m => m.IsConnected).Returns(false); // constructed before the connect: no summary until it happens
        var service = new RelayHistoryService(_mqtt.Object, _channels, _identity, _storage.Object, () => _peers, NullLogger<RelayHistoryService>.Instance)
        {
            RequestTimeout = TimeSpan.FromMilliseconds(300),
        };
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        return service;
    }

    private static readonly ConversationKey Chan = ConversationKey.ForChannel("LongFast");

    private string ChanId(RelayHistoryService s) => s.ConversationIdFor(Chan)!.ToString();

    private static RelayResponse Page(string op, int count, long oldest, long newest, bool more = false, ConversationStatus? status = null)
        => new() { Op = op, Count = count, More = more, OldestMs = oldest, NewestMs = newest, Status = status };

    [Fact]
    public async Task ConversationIdFor_ChannelUsesTheHashOfItsKey_AndDirectUsesBothNodes()
    {
        var s = await CreateAsync();
        var hash = _channels.Channels[0].Hash;
        Assert.Equal(ConversationId.Channel("LongFast", hash), s.ConversationIdFor(Chan));
        var me = _identity.Current!.NodeNum;
        Assert.Equal(ConversationId.Direct(me, 0x1234), s.ConversationIdFor(ConversationKey.ForDirect(0x1234)));
        Assert.Null(s.ConversationIdFor(ConversationKey.ForChannel("Unknown")));
        Assert.Null(s.ConversationIdFor(ConversationKey.ForDirect(me))); // a chat with ourselves has no id
    }

    [Fact]
    public async Task Summary_IsSentOnConnect_WithChannelsDmPeersAndSeenTimes_AndSetsTheDots()
    {
        _peers = [0x1234];
        var s = await CreateAsync();
        var chan = ChanId(s);
        var dm = s.ConversationIdFor(ConversationKey.ForDirect(0x1234))!.ToString();
        _store[RelayHistoryService.SeenStorageKey] = $"{{\"{chan}\":777}}";
        _responder = r => new RelayResponse
        {
            Op = r.Op,
            Statuses = [new ConversationStatus(chan, true, true, 5, 900), new ConversationStatus(dm, false, false, 0, null)],
        };
        var changed = 0;
        s.OnChanged += () => changed++;

        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
        await Eventually(() => s.HasActivity(Chan));

        var req = Assert.Single(_requests);
        Assert.Equal(RelayOps.Summary, req.Op);
        Assert.Equal(new[] { chan, dm }, req.Conversations);
        Assert.Equal(777, req.SeenMs![chan]);
        Assert.False(req.SeenMs!.ContainsKey(dm));
        Assert.True(s.GetStatus(Chan)!.Kept);
        Assert.False(s.HasActivity(ConversationKey.ForDirect(0x1234)));
        Assert.True(changed > 0);
    }

    [Fact]
    public async Task AdminChangedPush_RaisesAdminRequestsChanged_WithTheCount()
    {
        var s = await CreateAsync();
        var counts = new List<int>();
        s.AdminRequestsChanged += counts.Add;
        var changed = 0;
        s.OnChanged += () => changed++;

        _mqtt.Raise(m => m.RelayResponseReceived += null, new RelayResponse { Op = RelayOps.AdminChanged, Count = 3 });
        _mqtt.Raise(m => m.RelayResponseReceived += null, new RelayResponse { Op = RelayOps.AdminChanged });

        Assert.Equal(new[] { 3, 0 }, counts);
        Assert.Equal(0, changed); // not a conversation status
    }

    [Fact]
    public async Task Summary_ReportsStoredDmsWithNewPeers_SoTheirThreadsCanBeAdded()
    {
        _peers = [0x1234];
        var s = await CreateAsync();
        var me = _identity.Current!.NodeNum;
        var known = ConversationId.Direct(me, 0x1234).ToString();
        var newcomer = ConversationId.Direct(me, 0x5678).ToString();
        var others = ConversationId.Direct(0x1111, 0x2222).ToString(); // not ours: never added
        _responder = r => new RelayResponse
        {
            Op = r.Op,
            Statuses = [new ConversationStatus(known, true, false, 1, 9), new ConversationStatus(newcomer, true, false, 2, 10), new ConversationStatus(others, true, false, 1, 9)],
        };
        IReadOnlyList<uint>? found = null;
        s.DirectConversationsFound += p => found = p;

        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
        await Eventually(() => found is not null);

        Assert.Equal(new uint[] { 0x5678 }, found);
        Assert.True(s.HasActivity(ConversationKey.ForDirect(0x5678)));
    }

    [Fact]
    public async Task Open_FirstFetchesTheNewestPage_ThenOnlyWhatIsNewer_AndMarksSeen()
    {
        var s = await CreateAsync();
        var chan = ChanId(s);
        _responder = r => r.Op switch
        {
            RelayOps.Fetch when r.SinceMs is null => Page(r.Op!, 100, 1000, 5000, more: true, new ConversationStatus(chan, true, true, 100, 5000)),
            RelayOps.Fetch => Page(r.Op!, 2, 5100, 5200),
            _ => new RelayResponse { Op = r.Op },
        };

        var first = await s.OpenAsync(Chan);

        Assert.Equal(new HistoryFetchResult(true, 100, true, null), first);
        Assert.Equal([RelayOps.Watch, RelayOps.Fetch], _requests.Select(r => r.Op));
        Assert.Equal(chan, _requests[0].Conversation);
        Assert.Equal(RelayProtocol.ThreadPageSize, _requests[1].Limit);
        Assert.Null(_requests[1].SinceMs);
        Assert.True(s.CanLoadEarlier(Chan));
        Assert.False(s.HasActivity(Chan));
        Assert.Contains("5000", _store[RelayHistoryService.SeenStorageKey]);

        _requests.Clear();
        var second = await s.OpenAsync(Chan);

        Assert.Equal(new HistoryFetchResult(true, 2, false, null), second);
        Assert.Equal(5000, _requests[1].SinceMs);
        Assert.Null(_requests[1].BeforeMs);
        Assert.True(s.CanLoadEarlier(Chan), "an incremental fetch does not change what is above the oldest loaded packet");
    }

    [Fact]
    public async Task Open_WithALongGap_PagesBackThroughIt()
    {
        var s = await CreateAsync();
        _responder = r => r switch
        {
            { Op: RelayOps.Fetch, SinceMs: null } => Page(r.Op, 3, 1000, 2000),
            { Op: RelayOps.Fetch, BeforeMs: null } => Page(r.Op, 100, 3000, 9000, more: true),
            { Op: RelayOps.Fetch } => Page(r.Op, 5, 2100, 2900),
            _ => new RelayResponse { Op = r.Op },
        };
        await s.OpenAsync(Chan);
        _requests.Clear();

        var result = await s.OpenAsync(Chan);

        Assert.Equal(new HistoryFetchResult(true, 105, false, null), result);
        var fetches = _requests.Where(r => r.Op == RelayOps.Fetch).ToList();
        Assert.Equal(2, fetches.Count);
        Assert.Equal(2000, fetches[0].SinceMs);
        Assert.Equal(3000, fetches[1].BeforeMs);
        Assert.Equal(2000, fetches[1].SinceMs);
    }

    [Fact]
    public async Task LoadEarlier_FetchesBeforeTheOldestLoaded_AndUpdatesCanLoadEarlier()
    {
        var s = await CreateAsync();
        _responder = r => r.Op == RelayOps.Fetch
            ? (r.BeforeMs is null ? Page(r.Op, 100, 1000, 5000, more: true) : Page(r.Op, 40, 200, 900))
            : new RelayResponse { Op = r.Op };
        await s.OpenAsync(Chan);
        Assert.True(s.CanLoadEarlier(Chan));

        var result = await s.LoadEarlierAsync(Chan);

        Assert.Equal(new HistoryFetchResult(true, 40, false, null), result);
        Assert.Equal(1000, _requests.Last().BeforeMs);
        Assert.False(s.CanLoadEarlier(Chan));

        _requests.Clear();
        await s.OpenAsync(Chan); // the newest end did not move down
        Assert.Equal(5000, _requests.Last().SinceMs);
    }

    [Fact]
    public async Task Close_WatchesNothing()
    {
        var s = await CreateAsync();
        await s.OpenAsync(Chan);
        _requests.Clear();
        await s.CloseAsync();
        var r = Assert.Single(_requests);
        Assert.Equal(RelayOps.Watch, r.Op);
        Assert.Null(r.Conversation);
    }

    [Fact]
    public async Task Close_ByAViewThatWasReplaced_LeavesTheNewViewsWatchAlone()
    {
        var s = await CreateAsync();
        var oldView = new object();
        var newView = new object();
        await s.OpenAsync(Chan, oldView);
        await s.OpenAsync(Chan, newView); // the same thread, now shown by another view
        _requests.Clear();

        await s.CloseAsync(oldView); // the old view is disposed after the new one opened

        Assert.Empty(_requests);
        await s.CloseAsync(newView);
        Assert.Equal(RelayOps.Watch, Assert.Single(_requests).Op);
    }

    [Fact]
    public async Task Map_FetchesThePrimaryChannelOncePerPageLoad()
    {
        var s = await CreateAsync();
        _responder = r => Page(r.Op, 50, 1, 2);

        var first = await s.LoadMapAsync();
        var second = await s.LoadMapAsync();

        Assert.True(first.Ok);
        Assert.Equal(50, first.Count);
        Assert.True(second.Ok);
        var fetch = Assert.Single(_requests);
        Assert.Equal(RelayProtocol.MaxFetchLimit, fetch.Limit);
        Assert.Equal(ChanId(s), fetch.Conversation);
    }

    [Fact]
    public async Task Open_NotStoredOnTheRelay_FetchesNothing_AndIsNoError()
    {
        var s = await CreateAsync();
        var chan = ChanId(s);
        _responder = r => r.Op == RelayOps.Watch
            ? new RelayResponse { Op = r.Op, Status = new ConversationStatus(chan, false, false, 0, null) }
            : Page(r.Op!, 5, 1, 2);

        var result = await s.OpenAsync(Chan);

        Assert.Equal(new HistoryFetchResult(true, 0, false, null), result);
        Assert.Null(HistoryNotice.ErrorText(result));
        Assert.DoesNotContain(_requests, r => r.Op == RelayOps.Fetch);
    }

    [Fact]
    public async Task Open_StoredButEmpty_IsNoError()
    {
        var s = await CreateAsync();
        var chan = ChanId(s);
        var status = new ConversationStatus(chan, true, false, 0, null);
        _responder = r => r.Op == RelayOps.Watch
            ? new RelayResponse { Op = r.Op, Status = status }
            : new RelayResponse { Op = r.Op, Count = 0, Status = status };

        var result = await s.OpenAsync(Chan);

        Assert.Equal(new HistoryFetchResult(true, 0, false, null), result);
        Assert.Null(HistoryNotice.ErrorText(result));
        Assert.Contains(_requests, r => r.Op == RelayOps.Fetch);
    }

    [Fact]
    public async Task Map_AfterAFailure_CanBeTriedAgain()
    {
        var s = await CreateAsync();
        _responder = r => new RelayResponse { Op = r.Op, Error = RelayErrors.Busy };
        Assert.False((await s.LoadMapAsync()).Ok);
        _responder = r => Page(r.Op, 1, 1, 2);
        Assert.True((await s.LoadMapAsync()).Ok);
        Assert.Equal(2, _requests.Count);
    }

    [Fact]
    public async Task SeenTimes_AreSavedAndLoadedAgain()
    {
        var s = await CreateAsync();
        _responder = r => r.Op == RelayOps.Fetch ? Page(r.Op, 1, 100, 4242) : new RelayResponse { Op = r.Op };
        await s.OpenAsync(Chan);
        var saved = _store[RelayHistoryService.SeenStorageKey];
        Assert.Contains(ChanId(s), saved);
        Assert.Contains("4242", saved);

        var again = await CreateAsync(); // a new page load
        _requests.Clear();
        _peers = [];
        await again.RefreshSummaryAsync();
        Assert.Equal(4242, _requests[0].SeenMs![ChanId(again)]);
    }

    [Fact]
    public async Task ErrorAnswers_AreResults_NotExceptions()
    {
        var s = await CreateAsync();
        _responder = r => new RelayResponse { Op = r.Op, Error = RelayErrors.Busy };
        var result = await s.OpenAsync(Chan);
        Assert.Equal(new HistoryFetchResult(false, 0, false, RelayErrors.Busy), result);

        Assert.False((await s.LoadEarlierAsync(Chan)).Ok);
        Assert.Equal(RelayErrors.Busy, (await s.AdminListAsync()).Error);
        Assert.Equal(new RelayResult(false, RelayErrors.Busy), await s.KeepAsync(s.ConversationIdFor(Chan)!));
        Assert.Equal(RelayErrors.Busy, (await s.PurgeAsync(null)).Error);
    }

    [Fact]
    public async Task NoAnswer_TimesOut_AsAResult()
    {
        var s = await CreateAsync();
        _responder = _ => null;
        var result = await s.OpenAsync(Chan);
        Assert.False(result.Ok);
        Assert.Equal("timeout", result.Error);
        Assert.False(s.IsFetching);
    }

    [Fact]
    public async Task NotConnected_IsAResult()
    {
        var s = await CreateAsync();
        _mqtt.Setup(m => m.SendRelayRequestAsync(It.IsAny<RelayRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("not connected"));
        var result = await s.OpenAsync(Chan);
        Assert.Equal("not-connected", result.Error);
    }

    [Fact]
    public async Task Answers_AreMatchedById_NotByOrder()
    {
        var s = await CreateAsync();
        RelayResponse? stray = null;
        _responder = r => { stray = new RelayResponse { Op = RelayOps.AdminPurge, Id = "other", Count = 99 }; return null; };
        _mqtt.Setup(m => m.SendRelayRequestAsync(It.IsAny<RelayRequest>(), It.IsAny<CancellationToken>()))
            .Returns((RelayRequest r, CancellationToken _) =>
            {
                _mqtt.Raise(m => m.RelayResponseReceived += null, new RelayResponse { Op = r.Op, Id = "not-ours", Count = 99 });
                _mqtt.Raise(m => m.RelayResponseReceived += null, new RelayResponse { Op = r.Op, Id = r.Id, Count = 7 });
                return Task.CompletedTask;
            });
        Assert.Equal(7, (await s.PurgeAsync(null)).Value);
        Assert.Null(stray);
    }

    [Fact]
    public async Task AdminCalls_SendTheirOps_AndReturnTheAnswers()
    {
        var s = await CreateAsync();
        var chan = s.ConversationIdFor(Chan)!;
        var overview = new AdminOverview(50_000, 12, [new KeptChannelInfo(chan.ToString(), "!0a0b0c0d", 5)], [new ConversationUsage(chan.ToString(), 12, 0, 1, 2)]);
        _responder = r => r.Op switch
        {
            RelayOps.AdminList => new RelayResponse { Op = r.Op, Admin = overview },
            RelayOps.AdminKeep => new RelayResponse { Op = r.Op, Status = new ConversationStatus(chan.ToString(), true, true, 0, null) },
            RelayOps.AdminPurge => new RelayResponse { Op = r.Op, Count = 12 },
            _ => new RelayResponse { Op = r.Op },
        };

        Assert.Equal(overview, (await s.AdminListAsync()).Value);
        Assert.True((await s.KeepAsync(chan)).Ok);
        Assert.True(s.GetStatus(Chan)!.Kept);
        Assert.True((await s.UnkeepAsync(chan)).Ok);
        Assert.False(s.GetStatus(Chan)!.Kept);
        Assert.Equal(12, (await s.PurgeAsync(chan)).Value);
        Assert.Equal(12, (await s.PurgeAsync(null)).Value);

        Assert.Equal([RelayOps.AdminList, RelayOps.AdminKeep, RelayOps.AdminUnkeep, RelayOps.AdminPurge, RelayOps.AdminPurge], _requests.Select(r => r.Op));
        Assert.Equal(chan.ToString(), _requests[1].Conversation);
        Assert.Null(_requests[4].Conversation);
    }

    // ---- Phase 2a: leases, access requests, admin ops ----

    [Fact]
    public async Task AddLease_SendsTheConversation_AndAppliesTheAnswersStatus()
    {
        _access = RelayAccess.Approved;
        var s = await CreateAsync();
        var id = ChanId(s);
        _responder = r => new RelayResponse { Op = r.Op, Status = new ConversationStatus(id, true, false, 0, 5, Mine: true) };
        var changed = 0;
        s.OnChanged += () => changed++;

        Assert.True(s.CanLease);
        Assert.True((await s.AddLeaseAsync(Chan)).Ok);

        var req = Assert.Single(_requests);
        Assert.Equal((RelayOps.LeaseAdd, id), (req.Op, req.Conversation));
        Assert.True(s.GetStatus(Chan)!.Mine);
        Assert.True(changed > 0);
    }

    [Fact]
    public async Task AddLease_WithoutStatusInTheAnswer_MarksItMineLocally()
    {
        var s = await CreateAsync();
        Assert.True((await s.AddLeaseAsync(Chan)).Ok);
        Assert.True(s.GetStatus(Chan) is { Mine: true, Stored: true });
    }

    [Fact]
    public async Task AddLease_Refused_ReturnsTheRelaysError_AndKeepsTheStatus()
    {
        var s = await CreateAsync();
        _responder = r => new RelayResponse { Op = r.Op, Error = RelayErrors.Forbidden };
        Assert.Equal(new RelayResult(false, RelayErrors.Forbidden), await s.AddLeaseAsync(Chan));
        Assert.Null(s.GetStatus(Chan));
    }

    [Fact]
    public async Task UnknownConversation_FailsWithoutAsking()
    {
        var s = await CreateAsync();
        var none = ConversationKey.ForChannel("Unknown");
        Assert.Equal("no-conversation", (await s.AddLeaseAsync(none)).Error);
        Assert.Equal("no-conversation", (await s.RemoveLeaseAsync(none)).Error);
        Assert.Equal("no-conversation", (await s.RequestAccessAsync(none)).Error);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task RemoveLease_ClearsMine_AndKeepsWhatOthersStillStore()
    {
        var s = await CreateAsync();
        var id = ChanId(s);
        await s.AddLeaseAsync(Chan);
        _responder = r => new RelayResponse { Op = r.Op, Status = new ConversationStatus(id, true, false, 0, null, Mine: false) };
        Assert.True((await s.RemoveLeaseAsync(Chan)).Ok);
        Assert.Equal(RelayOps.LeaseRemove, _requests[^1].Op);
        Assert.True(s.GetStatus(Chan) is { Mine: false, Stored: true });

        _responder = r => new RelayResponse { Op = r.Op };
        Assert.True((await s.RemoveLeaseAsync(id)).Ok); // by id (the lease list in Settings)
        Assert.True(s.GetStatus(Chan) is { Mine: false, Stored: false });
    }

    [Fact]
    public async Task RequestAccess_SendsMyLongNameAsLabel_AndShowsPending()
    {
        var s = await CreateAsync();
        var id = ChanId(s);
        _responder = r => new RelayResponse { Op = r.Op, Status = new ConversationStatus(id, false, false, 0, null, Request: RelayRequestStates.Pending) };

        Assert.True((await s.RequestAccessAsync(Chan)).Ok);

        var req = Assert.Single(_requests);
        Assert.Equal(RelayOps.AccessRequest, req.Op);
        Assert.Equal(id, req.Conversation);
        Assert.Equal(_identity.Current!.LongName, req.Label);
        Assert.Equal(RelayRequestStates.Pending, s.GetStatus(Chan)!.Request);
    }

    [Fact]
    public async Task RequestAccess_Full_IsBusy()
    {
        var s = await CreateAsync();
        _responder = r => new RelayResponse { Op = r.Op, Error = RelayErrors.Busy };
        Assert.Equal(RelayErrors.Busy, (await s.RequestAccessAsync(Chan)).Error);
    }

    [Fact]
    public async Task StatusAnswers_KeepTheSummarysDot_WhileTakingMineAndRequest()
    {
        var s = await CreateAsync();
        var id = ChanId(s);
        _responder = r => r.Op == RelayOps.Summary
            ? new RelayResponse { Op = r.Op, Statuses = [new ConversationStatus(id, true, false, 4, 9)] }
            : new RelayResponse { Op = r.Op, Status = new ConversationStatus(id, true, false, 99, 9, Mine: true) };
        await s.RefreshSummaryAsync();
        await s.AddLeaseAsync(Chan);
        Assert.True(s.GetStatus(Chan) is { Mine: true, Newer: 4 });
    }

    [Fact]
    public async Task ListLeases_ReturnsTheIds_AndErrors()
    {
        var s = await CreateAsync();
        _responder = r => new RelayResponse { Op = r.Op, Leases = ["a", "b"] };
        var ok = await s.ListLeasesAsync();
        Assert.Equal(["a", "b"], ok.Value!);
        Assert.Equal(RelayOps.LeaseList, _requests[0].Op);

        _responder = r => new RelayResponse { Op = r.Op, Error = RelayErrors.Forbidden };
        Assert.Equal(RelayErrors.Forbidden, (await s.ListLeasesAsync()).Error);
    }

    [Fact]
    public async Task RemoveAllLeases_ClearsMineFlags_AndReturnsTheCount()
    {
        var s = await CreateAsync();
        await s.AddLeaseAsync(Chan);
        _responder = r => new RelayResponse { Op = r.Op, Count = 3 };
        var result = await s.RemoveAllLeasesAsync();
        Assert.Equal(3, result.Value);
        Assert.Equal(RelayOps.LeaseRemoveAll, _requests[^1].Op);
        Assert.False(s.GetStatus(Chan)!.Mine);
    }

    [Fact]
    public async Task WithdrawForReinstall_Anonymous_HasNothingToWithdraw()
    {
        var s = await CreateAsync();
        Assert.True((await s.WithdrawForReinstallAsync()).Ok);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task WithdrawForReinstall_Approved_SendsRemoveAll()
    {
        _access = RelayAccess.Approved;
        var s = await CreateAsync();
        _responder = r => new RelayResponse { Op = r.Op, Count = 2 };
        Assert.True((await s.WithdrawForReinstallAsync()).Ok);
        Assert.Equal(RelayOps.LeaseRemoveAll, Assert.Single(_requests).Op);
    }

    [Fact]
    public async Task WithdrawForReinstall_NoAnswer_TimesOutAtItsOwnLimit_NotTheRequestTimeout()
    {
        _access = RelayAccess.Approved;
        var s = await CreateAsync();
        s.RequestTimeout = TimeSpan.FromSeconds(30);
        s.ReinstallTimeout = TimeSpan.FromMilliseconds(100);
        _responder = _ => null;
        var started = DateTime.UtcNow;
        var result = await s.WithdrawForReinstallAsync();
        Assert.Equal(new RelayResult(false, "timeout"), result);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WithdrawForReinstall_Refused_ReturnsTheError()
    {
        _access = RelayAccess.Admin;
        var s = await CreateAsync();
        _responder = r => new RelayResponse { Op = r.Op, Error = RelayErrors.Forbidden };
        Assert.Equal(RelayErrors.Forbidden, (await s.WithdrawForReinstallAsync()).Error);
    }

    [Fact]
    public async Task AdminKeyOps_SendTheKey_AndMapErrors()
    {
        var s = await CreateAsync();
        Assert.True((await s.ApproveAsync("KEY1")).Ok);
        Assert.True((await s.DenyAsync("KEY2")).Ok);
        Assert.True((await s.RevokeAsync("KEY3")).Ok);
        Assert.Equal([(RelayOps.AdminApprove, "KEY1"), (RelayOps.AdminDeny, "KEY2"), (RelayOps.AdminRevoke, "KEY3")],
            _requests.Select(r => (r.Op, r.Key!)));

        _responder = r => new RelayResponse { Op = r.Op, Error = RelayErrors.Forbidden };
        Assert.Equal(RelayErrors.Forbidden, (await s.ApproveAsync("KEY1")).Error);
    }

    [Fact]
    public async Task AdminClearLeases_OneOwnerOrAll_AndClearRequests()
    {
        var s = await CreateAsync();
        _responder = r => new RelayResponse { Op = r.Op, Count = 2 };
        Assert.Equal(2, (await s.ClearLeasesAsync("conv", "OWNERKEY")).Value);
        Assert.Equal(2, (await s.ClearLeasesAsync("conv")).Value);
        Assert.Equal(2, (await s.ClearRequestsAsync()).Value);
        Assert.Equal((RelayOps.AdminClearLease, "conv", "OWNERKEY"), (_requests[0].Op, _requests[0].Conversation, _requests[0].Key));
        Assert.Null(_requests[1].Key);
        Assert.Equal(RelayOps.AdminClearRequests, _requests[2].Op);
    }

    [Fact]
    public async Task AdminList_CarriesRequestsApprovedAndLeases()
    {
        var s = await CreateAsync();
        var overview = new AdminOverview(10, 0, [], [],
            [new AccessRequestInfo("k", "!0000000a", "Alice", "Hiking", 1)], [new ApprovedInfo("k2", "!0000000b", "Bob", "!0000000c", 2, 1)],
            [new LeaseInfo("Hiking", "!0000000b", "k2", 3)]);
        _responder = r => new RelayResponse { Op = r.Op, Admin = overview };
        Assert.Equal(overview, (await s.AdminListAsync()).Value);
    }

    [Fact]
    public async Task CanLease_ApprovedOrAdmin_Only()
    {
        var s = await CreateAsync();
        Assert.False(s.CanLease);
        _access = RelayAccess.Approved;
        Assert.True(s.CanLease);
        _access = RelayAccess.Admin;
        Assert.True(s.CanLease);
    }

    [Fact]
    public async Task IsAdmin_FollowsTheRelaysAccess()
    {
        var s = await CreateAsync();
        Assert.False(s.IsAdmin);
        _access = RelayAccess.Admin;
        Assert.True(s.IsAdmin);
        Assert.Equal(RelayAccess.Admin, s.Access);
    }

    [Fact]
    public async Task StatusPush_UpdatesTheStatus_AndTheOpenThreadStaysSeen()
    {
        var s = await CreateAsync();
        var chan = ChanId(s);
        var other = ConversationId.Channel("Other", 9).ToString();
        await _channels.SaveAsync([new ChannelConfig("LongFast", "AQ=="), new ChannelConfig("Other", "AQ==")]);
        await s.OpenAsync(Chan);

        _mqtt.Raise(m => m.RelayResponseReceived += null, new RelayResponse { Op = RelayOps.Status, Status = new ConversationStatus(chan, true, false, 3, 8000) });
        await Eventually(() => s.GetStatus(Chan)?.NewestMs == 8000);
        Assert.False(s.HasActivity(Chan), "the thread is open: what arrives is in front of the user");

        var otherKey = ConversationKey.ForChannel("Other");
        var otherId = s.ConversationIdFor(otherKey)!.ToString();
        _mqtt.Raise(m => m.RelayResponseReceived += null, new RelayResponse { Op = RelayOps.Status, Status = new ConversationStatus(otherId, true, false, 2, 10) });
        Assert.True(s.GetStatus(otherKey)?.Stored);
        // A push counts Newer against no seen time (everything stored), so only the summary may light the dot.
        Assert.False(s.HasActivity(otherKey));
        Assert.NotNull(other);
    }

    [Fact]
    public async Task Reconnect_WatchesAndFetchesTheOpenThreadAgain()
    {
        var s = await CreateAsync();
        _responder = r => r.Op == RelayOps.Fetch ? Page(r.Op, 1, 100, 500) : new RelayResponse { Op = r.Op };
        await s.OpenAsync(Chan);
        _requests.Clear();

        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
        await Eventually(() => _requests.Any(r => r.Op == RelayOps.Fetch));

        Assert.Contains(_requests, r => r.Op == RelayOps.Watch);
        Assert.Equal(500, _requests.First(r => r.Op == RelayOps.Fetch).SinceMs);
    }

    [Fact]
    public async Task Fetching_IsReportedWhileAFetchRuns()
    {
        var s = await CreateAsync();
        var release = new TaskCompletionSource();
        var during = false;
        _mqtt.Setup(m => m.SendRelayRequestAsync(It.IsAny<RelayRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (RelayRequest r, CancellationToken _) =>
            {
                if (r.Op == RelayOps.Fetch) { during = s.IsFetching; await release.Task; }
                _mqtt.Raise(m => m.RelayResponseReceived += null, Page(r.Op, 0, 0, 0) with { Id = r.Id });
            });
        release.SetResult();
        await s.OpenAsync(Chan);
        Assert.True(during);
        Assert.False(s.IsFetching);
    }

    // ---- Review fixes: gaps, live packets, disconnects, open order, map ----

    private byte[] ChannelPacket(uint from, uint id) => new Meshtastic.Protobufs.ServiceEnvelope
    {
        Packet = new Meshtastic.Protobufs.MeshPacket { From = from, To = 0xFFFFFFFF, Channel = _channels.Channels[0].Hash, Id = id },
        ChannelId = "LongFast",
        GatewayId = "!gate",
    }.ToByteArray();

    private void Live(byte[] payload, long relayMs, bool replayed = false, string topic = "msh/US/2/e/LongFast/!gate")
        => _mqtt.Raise(m => m.RawMessageReceived += null, topic, payload, DateTimeOffset.FromUnixTimeMilliseconds(relayMs).UtcDateTime, replayed);

    private long? Seen(RelayHistoryService s)
        => _store.TryGetValue(RelayHistoryService.SeenStorageKey, out var json)
            && System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, long>>(json)!.TryGetValue(ChanId(s), out var v) ? v : null;

    [Fact]
    public async Task Open_GapPageFails_TheLoadedRangeStays_SoTheNextOpenAsksForTheWholeGapAgain()
    {
        var s = await CreateAsync();
        _responder = r => r switch
        {
            { Op: RelayOps.Fetch, SinceMs: null } => Page(r.Op, 3, 1000, 2000),
            { Op: RelayOps.Fetch, BeforeMs: null } => Page(r.Op, 100, 3000, 9000, more: true),
            { Op: RelayOps.Fetch } => new RelayResponse { Op = r.Op, Error = RelayErrors.Busy },
            _ => new RelayResponse { Op = r.Op },
        };
        await s.OpenAsync(Chan);

        Assert.False((await s.OpenAsync(Chan)).Ok); // page 1 arrived, page 2 failed
        _requests.Clear();
        await s.OpenAsync(Chan);

        Assert.Equal(2000, _requests.First(r => r.Op == RelayOps.Fetch).SinceMs); // not 9000: nothing between 2000 and 3000 is skipped
    }

    [Fact]
    public async Task Open_GapLongerThanThePageCap_KeepsTheNewestPart_AndLoadEarlierContinuesThroughTheRest()
    {
        var s = await CreateAsync();
        _responder = r => r switch
        {
            { Op: RelayOps.Fetch, SinceMs: null, BeforeMs: null } => Page(r.Op, 3, 1000, 2000),
            { Op: RelayOps.Fetch, SinceMs: not null } => Page(r.Op, 100, (r.BeforeMs ?? 100_000) - 1000, (r.BeforeMs ?? 100_000) - 1, more: true),
            { Op: RelayOps.Fetch } => Page(r.Op, 100, r.BeforeMs!.Value - 1000, r.BeforeMs.Value - 1, more: true),
            _ => new RelayResponse { Op = r.Op },
        };
        await s.OpenAsync(Chan);
        _requests.Clear();

        var result = await s.OpenAsync(Chan);

        Assert.Equal(new HistoryFetchResult(true, 100 * RelayHistoryService.MaxGapPages, true, null), result);
        Assert.Equal(RelayHistoryService.MaxGapPages, _requests.Count(r => r.Op == RelayOps.Fetch));
        Assert.True(s.CanLoadEarlier(Chan));
        _requests.Clear();
        await s.LoadEarlierAsync(Chan);
        Assert.Equal(80_000, _requests.Single(r => r.Op == RelayOps.Fetch).BeforeMs); // down from the oldest page of the gap
        _requests.Clear();
        await s.OpenAsync(Chan);
        Assert.Equal(99_999, _requests.First(r => r.Op == RelayOps.Fetch).SinceMs);
    }

    [Fact]
    public async Task LivePackets_InTheOpenThread_AreSeen_AndExtendTheLoadedRange()
    {
        var s = await CreateAsync();
        _responder = r => r.Op == RelayOps.Fetch ? Page(r.Op, 1, 100, 500) : new RelayResponse { Op = r.Op };
        Live(ChannelPacket(0x1111, 1), 300); // before the thread is open: nothing
        await s.OpenAsync(Chan);
        Assert.Equal(500, Seen(s));

        Live(ChannelPacket(0x1111, 2), 900);
        await Eventually(() => Seen(s) == 900);
        Live(ChannelPacket(0x1111, 3), 950, replayed: true); // history is not "live"
        Live(ChannelPacket(0x1111, 4), 990, topic: "msh/US/2/e/PKI/!gate"); // another conversation
        await Task.Delay(30);
        Assert.Equal(900, Seen(s));

        _requests.Clear();
        await s.OpenAsync(Chan);
        Assert.Equal(900, _requests.First(r => r.Op == RelayOps.Fetch).SinceMs);
    }

    [Fact]
    public async Task LivePackets_AfterADisconnect_WaitForTheGapToBeLoaded()
    {
        var s = await CreateAsync();
        _responder = r => r.Op == RelayOps.Fetch ? Page(r.Op, 1, 100, 500) : new RelayResponse { Op = r.Op };
        await s.OpenAsync(Chan);
        _mqtt.SetupGet(m => m.IsConnected).Returns(false);
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, false);

        Live(ChannelPacket(0x1111, 2), 900); // the gap since 500 is not loaded yet: this must not move the range past it
        await Task.Delay(30);

        _requests.Clear();
        await s.OpenAsync(Chan);
        Assert.Equal(500, _requests.First(r => r.Op == RelayOps.Fetch).SinceMs);
    }

    [Fact]
    public async Task Disconnect_FailsWaitingRequestsAtOnce_AndTheReconnectReopensWithoutWaiting()
    {
        var s = await CreateAsync();
        s.RequestTimeout = TimeSpan.FromSeconds(30);
        var answerFetches = false;
        _responder = r => r.Op != RelayOps.Fetch ? new RelayResponse { Op = r.Op } : answerFetches ? Page(r.Op, 1, 100, 500) : null;

        var open = s.OpenAsync(Chan);
        await Eventually(() => _requests.Any(r => r.Op == RelayOps.Fetch));
        _mqtt.SetupGet(m => m.IsConnected).Returns(false);
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, false);

        var result = await open.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("not-connected", result.Error);
        Assert.Equal("not-connected", s.OpenResult?.Error); // the thread shows "Couldn't load history … Tap to retry"

        answerFetches = true;
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
        await Eventually(() => s.OpenResult is { Ok: true }); // reopened by itself; the error clears
    }

    [Fact]
    public async Task Opens_RunInTheOrderAsked_AndOnesReplacedWhileWaitingAreSkipped()
    {
        await _channels.SaveAsync([new ChannelConfig("LongFast", "AQ=="), new ChannelConfig("B", "AQ=="), new ChannelConfig("C", "AQ=="), new ChannelConfig("D", "AQ==")]);
        var s = await CreateAsync();
        var b = ConversationKey.ForChannel("B");
        var bId = s.ConversationIdFor(b)!.ToString();
        RelayRequest? held = null;
        _responder = r =>
        {
            if (r is { Op: RelayOps.Watch } && r.Conversation == bId && held is null) { held = r; return null; } // B's watch answers late
            return r.Op == RelayOps.Fetch ? Page(r.Op, 1, 100, 500) : new RelayResponse { Op = r.Op };
        };

        var openB = s.OpenAsync(b);
        var openC = s.OpenAsync(ConversationKey.ForChannel("C")); // replaced by D before its turn
        var openD = s.OpenAsync(ConversationKey.ForChannel("D"));
        await Task.Delay(30);
        Assert.Single(_requests, r => r.Op == RelayOps.Watch); // C and D wait for B

        _mqtt.Raise(m => m.RelayResponseReceived += null, new RelayResponse { Op = RelayOps.Watch, Id = held!.Id });
        await Task.WhenAll(openB, openC, openD).WaitAsync(TimeSpan.FromSeconds(2));

        var watched = _requests.Where(r => r.Op == RelayOps.Watch).Select(r => r.Conversation).ToList();
        Assert.Equal(new[] { bId, s.ConversationIdFor(ConversationKey.ForChannel("D"))!.ToString() }, watched);
        Assert.Equal("cancelled", (await openC).Error);
        Assert.True(s.OpenResult?.Ok);
    }

    [Fact]
    public async Task Map_ChannelNotStoredYet_IsAskedAgain_AndAnotherPrimaryIsLoadedToo()
    {
        var s = await CreateAsync();
        var stored = false;
        _responder = r => Page(r.Op, stored ? 5 : 0, 1, 2, status: new ConversationStatus(r.Conversation!, stored, false, 0, null));

        await s.LoadMapAsync();
        stored = true;
        await s.LoadMapAsync(); // not stored the first time: asked again
        await s.LoadMapAsync(); // now loaded: not asked
        Assert.Equal(2, _requests.Count);

        await _channels.SaveAsync([new ChannelConfig("Other", "AQ=="), new ChannelConfig("LongFast", "AQ==")]);
        await s.LoadMapAsync();
        Assert.Equal(3, _requests.Count);
        Assert.Equal(s.ConversationIdFor(ConversationKey.ForChannel("Other"))!.ToString(), _requests.Last().Conversation);
    }

    [Fact]
    public async Task Map_AFailedAskForAChannelKnownNotStored_IsNoError_AndItIsStillAskedAgain()
    {
        var s = await CreateAsync();
        var fail = false;
        _responder = r => fail
            ? new RelayResponse { Op = r.Op, Error = RelayErrors.Busy }
            : Page(r.Op, 0, 1, 2, status: new ConversationStatus(r.Conversation!, false, false, 0, null));

        await s.LoadMapAsync(); // learns "not stored"
        fail = true;
        var result = await s.LoadMapAsync(); // asked again (an admin may keep it by now); the failure is not shown
        Assert.Equal(2, _requests.Count);
        Assert.True(result.Ok);
        Assert.Null(HistoryNotice.ErrorText(result));
    }

    [Fact]
    public async Task Map_AFailedAskWithNoKnownStatus_IsStillAnError()
    {
        var s = await CreateAsync();
        _responder = r => new RelayResponse { Op = r.Op, Error = RelayErrors.Busy };
        Assert.NotNull(HistoryNotice.ErrorText(await s.LoadMapAsync()));
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }
}
