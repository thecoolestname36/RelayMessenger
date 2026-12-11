using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// The relay's per-user side of history: access, keeper leases and access requests, admin operations and the load switch.
/// What the relay stores and the packets themselves are <c>HistorySync</c>'s (<see cref="HistorySyncTests"/>), which also
/// absorbs the status that lease, keep and access answers carry.
/// </summary>
public class RelayHistoryServiceTests
{
    private readonly Mock<IMqttService> _mqtt = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly Dictionary<string, string> _store = new();
    private readonly MeshIdentityService _identity;
    private readonly ChannelService _channels;
    private readonly List<RelayRequest> _requests = new();
    private Func<RelayRequest, RelayResponse?> _responder = r => new RelayResponse { Op = r.Op };
    private string _access = RelayAccess.Anonymous;

    public RelayHistoryServiceTests()
    {
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => _store.GetValueOrDefault(k));
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { _store[k] = v; return Task.CompletedTask; });
        _identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        _channels = TestChannels.WithLongFast(_storage.Object);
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
        return new RelayHistoryService(_mqtt.Object, _channels, _identity, _storage.Object, NullLogger<RelayHistoryService>.Instance)
        {
            RequestTimeout = TimeSpan.FromMilliseconds(300),
        };
    }

    private static readonly ConversationKey Chan = ConversationKey.ForChannel("LongFast");

    private string ChanId(RelayHistoryService s) => s.ConversationIdFor(Chan)!.ToString();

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
    public async Task NothingIsSentOnItsOwn_NotOnConnect_NotOnAChannelChange()
    {
        var s = await CreateAsync();
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
        await _channels.SaveAsync([new ChannelConfig("LongFast", "AQ=="), new ChannelConfig("Other", "AQ==")]);
        await Task.Delay(50);
        Assert.Empty(_requests); // the sync set and the stream are HistorySync's
        Assert.NotNull(s);
    }

    [Fact]
    public async Task Connect_RaisesChanged_BecauseAccessMayHaveChanged()
    {
        var s = await CreateAsync();
        var changed = 0;
        s.OnChanged += () => changed++;

        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);

        Assert.Equal(1, changed);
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
    public async Task ErrorAnswers_AreResults_NotExceptions()
    {
        var s = await CreateAsync();
        _responder = r => new RelayResponse { Op = r.Op, Error = RelayErrors.Busy };

        Assert.Equal(RelayErrors.Busy, (await s.AdminListAsync()).Error);
        Assert.Equal(new RelayResult(false, RelayErrors.Busy), await s.KeepAsync(s.ConversationIdFor(Chan)!));
        Assert.Equal(RelayErrors.Busy, (await s.PurgeAsync(null)).Error);
    }

    [Fact]
    public async Task NoAnswer_TimesOut_AsAResult()
    {
        var s = await CreateAsync();
        _responder = _ => null;
        var result = await s.AdminListAsync();
        Assert.False(result.Ok);
        Assert.Equal("timeout", result.Error);
    }

    [Fact]
    public async Task NotConnected_IsAResult()
    {
        var s = await CreateAsync();
        _mqtt.Setup(m => m.SendRelayRequestAsync(It.IsAny<RelayRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("not connected"));
        var result = await s.AdminListAsync();
        Assert.Equal("not-connected", result.Error);
    }

    [Fact]
    public async Task Answers_AreMatchedById_NotByOrder()
    {
        var s = await CreateAsync();
        _mqtt.Setup(m => m.SendRelayRequestAsync(It.IsAny<RelayRequest>(), It.IsAny<CancellationToken>()))
            .Returns((RelayRequest r, CancellationToken _) =>
            {
                _mqtt.Raise(m => m.RelayResponseReceived += null, new RelayResponse { Op = r.Op, Id = "not-ours", Count = 99 });
                _mqtt.Raise(m => m.RelayResponseReceived += null, new RelayResponse { Op = r.Op, Id = r.Id, Count = 7 });
                return Task.CompletedTask;
            });
        Assert.Equal(7, (await s.PurgeAsync(null)).Value);
    }

    [Fact]
    public async Task Disconnect_FailsWaitingRequestsAtOnce()
    {
        var s = await CreateAsync();
        s.RequestTimeout = TimeSpan.FromSeconds(30);
        _responder = _ => null;

        var waiting = s.AdminListAsync();
        await Eventually(() => _requests.Any(r => r.Op == RelayOps.AdminList));
        _mqtt.SetupGet(m => m.IsConnected).Returns(false);
        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, false);

        var result = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("not-connected", result.Error);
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
            RelayOps.AdminKeep => new RelayResponse { Op = r.Op, Status = new ConversationStatus(chan.ToString(), true, true) },
            RelayOps.AdminPurge => new RelayResponse { Op = r.Op, Count = 12 },
            _ => new RelayResponse { Op = r.Op },
        };

        Assert.Equal(overview, (await s.AdminListAsync()).Value);
        Assert.True((await s.KeepAsync(chan)).Ok);
        Assert.True((await s.UnkeepAsync(chan)).Ok);
        Assert.Equal(12, (await s.PurgeAsync(chan)).Value);
        Assert.Equal(12, (await s.PurgeAsync(null)).Value);

        Assert.Equal([RelayOps.AdminList, RelayOps.AdminKeep, RelayOps.AdminUnkeep, RelayOps.AdminPurge, RelayOps.AdminPurge], _requests.Select(r => r.Op));
        Assert.Equal(chan.ToString(), _requests[1].Conversation);
        Assert.Null(_requests[4].Conversation);
    }

    // ---- Leases, access requests, admin ops ----

    [Fact]
    public async Task AddLease_SendsTheConversation_AndRaisesChanged()
    {
        _access = RelayAccess.Approved;
        var s = await CreateAsync();
        var id = ChanId(s);
        _responder = r => new RelayResponse { Op = r.Op, Status = new ConversationStatus(id, true, false, Mine: true) };
        var changed = 0;
        s.OnChanged += () => changed++;

        Assert.True(s.CanLease);
        Assert.True((await s.AddLeaseAsync(Chan)).Ok);

        var req = Assert.Single(_requests);
        Assert.Equal((RelayOps.LeaseAdd, id), (req.Op, req.Conversation));
        Assert.True(changed > 0);
    }

    [Fact]
    public async Task AddLease_Refused_ReturnsTheRelaysError_AndRaisesNothing()
    {
        var s = await CreateAsync();
        _responder = r => new RelayResponse { Op = r.Op, Error = RelayErrors.Forbidden };
        var changed = 0;
        s.OnChanged += () => changed++;

        Assert.Equal(new RelayResult(false, RelayErrors.Forbidden), await s.AddLeaseAsync(Chan));
        Assert.Equal(0, changed);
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
    public async Task RemoveLease_ByKeyOrById_SendsLeaseRemove()
    {
        var s = await CreateAsync();
        var id = ChanId(s);
        Assert.True((await s.RemoveLeaseAsync(Chan)).Ok);
        Assert.True((await s.RemoveLeaseAsync(id)).Ok); // by id (the lease list in Settings)
        Assert.Equal([(RelayOps.LeaseRemove, id), (RelayOps.LeaseRemove, id)], _requests.Select(r => (r.Op, r.Conversation!)));
    }

    [Fact]
    public async Task RequestAccess_AnsweredWithOurOwnLease_CountsAsApproved_UntilTheNextConnect()
    {
        _access = RelayAccess.Anonymous;
        var s = await CreateAsync();
        var id = ChanId(s);
        _responder = r => new RelayResponse { Op = r.Op, Status = new ConversationStatus(id, true, false, Mine: true) };
        Assert.False(s.CanLease);

        Assert.True((await s.RequestAccessAsync(Chan)).Ok);

        Assert.Equal(RelayAccess.Approved, s.Access); // the relay approved at once (auto-approve): no reconnect needed
        Assert.True(s.CanLease);

        _mqtt.Raise(m => m.OnConnectionStatusChanged += null, false); // a new connect proves again
        Assert.Equal(RelayAccess.Anonymous, s.Access);
    }

    [Fact]
    public async Task RequestAccess_Pending_StaysAnonymous()
    {
        _access = RelayAccess.Anonymous;
        var s = await CreateAsync();
        var id = ChanId(s);
        _responder = r => new RelayResponse { Op = r.Op, Status = new ConversationStatus(id, false, false, Request: RelayRequestStates.Pending) };

        Assert.True((await s.RequestAccessAsync(Chan)).Ok);

        Assert.Equal(RelayAccess.Anonymous, s.Access);
    }

    [Fact]
    public async Task RequestAccess_SendsMyLongNameAsLabel()
    {
        var s = await CreateAsync();
        var id = ChanId(s);
        _responder = r => new RelayResponse { Op = r.Op, Status = new ConversationStatus(id, false, false, Request: RelayRequestStates.Pending) };

        Assert.True((await s.RequestAccessAsync(Chan)).Ok);

        var req = Assert.Single(_requests);
        Assert.Equal(RelayOps.AccessRequest, req.Op);
        Assert.Equal(id, req.Conversation);
        Assert.Equal(_identity.Current!.LongName, req.Label);
    }

    [Fact]
    public async Task RequestAccess_Full_IsBusy()
    {
        var s = await CreateAsync();
        _responder = r => new RelayResponse { Op = r.Op, Error = RelayErrors.Busy };
        Assert.Equal(RelayErrors.Busy, (await s.RequestAccessAsync(Chan)).Error);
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
    public async Task RemoveAllLeases_ReturnsTheCount()
    {
        var s = await CreateAsync();
        _responder = r => new RelayResponse { Op = r.Op, Count = 3 };
        var result = await s.RemoveAllLeasesAsync();
        Assert.Equal(3, result.Value);
        Assert.Equal(RelayOps.LeaseRemoveAll, _requests[^1].Op);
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

    // ---- The load switch, release on change ----

    private static readonly ConversationKey Dm = ConversationKey.ForDirect(0x1234);

    [Fact]
    public async Task SetLoadHistory_SavesTheChoice_AndRaisesChanged()
    {
        var s = await CreateAsync();
        var changed = 0;
        s.OnChanged += () => changed++;

        await s.SetLoadHistoryAsync(Chan, false);
        await s.SetLoadHistoryAsync(Dm, false);

        Assert.False(s.LoadsHistory(Chan));
        Assert.False(s.LoadsHistory(Dm));
        Assert.False(_channels.Configs.Single(c => c.Name == "LongFast").LoadHistory);
        Assert.True(changed >= 2);
        Assert.Empty(_requests); // a per-device choice: never sent to the relay here (HistorySync re-sends the set)

        await s.SetLoadHistoryAsync(Chan, true);
        Assert.True(s.LoadsHistory(Chan));
    }

    [Fact]
    public async Task Dm_ChoiceIsLoadedBeforeTheFirstUse_SoAnOffDmStaysOff()
    {
        var s0 = await CreateAsync();
        await s0.SetLoadHistoryAsync(Dm, false); // saved in history_dm_choice
        s0.Dispose();

        var s = await CreateAsync(); // a new page load
        await s.Choices.EnsureLoadedAsync();

        Assert.False(s.LoadsHistory(Dm));
    }

    [Fact]
    public async Task LoadSwitch_AQuickOffThenOn_EndsOn_EvenWhileTheFirstSaveIsStillWriting()
    {
        var s = await CreateAsync();
        var gate = new TaskCompletionSource();
        var held = 0;
        // The first channel save waits on the gate (a slow storage write); later ones go through.
        _storage.Setup(x => x.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns(async (string k, string v) =>
        {
            if (k == "mesh_channels" && Interlocked.Increment(ref held) == 1) await gate.Task;
            _store[k] = v;
        });

        var off = s.SetLoadHistoryAsync(Chan, false);
        var on = s.SetLoadHistoryAsync(Chan, true);
        gate.SetResult();
        await Task.WhenAll(off, on).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(s.LoadsHistory(Chan)); // the last tap wins
        Assert.True(_channels.Configs.Single(c => c.Name == "LongFast").LoadHistory);
    }

    [Fact]
    public async Task ReleaseForChange_SendsLeaseRemoveForTheOldId()
    {
        _access = RelayAccess.Approved;
        var s = await CreateAsync();
        var old = ConversationId.Channel("Old", 0x42);
        _requests.Clear();

        await s.ReleaseForChangeAsync(old);

        var req = Assert.Single(_requests);
        Assert.Equal(RelayOps.LeaseRemove, req.Op);
        Assert.Equal(old.ToString(), req.Conversation);
    }

    [Fact]
    public async Task ChangeThenRelease_ReleasesOnlyAfterTheChangeIsSaved()
    {
        _access = RelayAccess.Approved;
        var s = await CreateAsync();
        var old = ConversationId.Channel("Old", 0x42);
        _requests.Clear();
        var sentDuringChange = -1;

        await s.ChangeThenReleaseAsync([old], () => { sentDuringChange = _requests.Count; return Task.CompletedTask; });

        Assert.Equal(0, sentDuringChange); // nothing reached the relay before the save
        var req = Assert.Single(_requests);
        Assert.Equal((RelayOps.LeaseRemove, old.ToString()), (req.Op, req.Conversation));
    }

    [Fact]
    public async Task ChangeThenRelease_AFailedSave_ReleasesNothing_AndThrows()
    {
        _access = RelayAccess.Approved;
        var s = await CreateAsync();
        _requests.Clear();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            s.ChangeThenReleaseAsync([ConversationId.Channel("Old", 0x42)], () => throw new InvalidOperationException("storage full")));

        Assert.Empty(_requests); // the channel still uses that conversation: its keep (and history) stays
    }

    [Fact]
    public async Task ReleaseForChange_IsNotSentWhenAnonymous()
    {
        _access = RelayAccess.Anonymous;
        var s = await CreateAsync();
        _requests.Clear();

        await s.ReleaseForChangeAsync(ConversationId.Channel("Old", 0x42));

        Assert.Empty(_requests);
    }

    [Fact]
    public async Task ReleaseForChange_IsNotSentWhenOffline()
    {
        _access = RelayAccess.Approved;
        var s = await CreateAsync();
        _mqtt.SetupGet(m => m.IsConnected).Returns(false);
        _requests.Clear();

        await s.ReleaseForChangeAsync(ConversationId.Channel("Old", 0x42));

        Assert.Empty(_requests);
    }

    [Fact]
    public async Task ReleaseForChange_ARelayThatNeverAnswers_DoesNotBlockBeyondTheShortTimeout()
    {
        _access = RelayAccess.Approved;
        var s = await CreateAsync();
        s.ReinstallTimeout = TimeSpan.FromMilliseconds(100);
        s.RequestTimeout = TimeSpan.FromSeconds(30);
        _responder = _ => null;

        await s.ReleaseForChangeAsync(ConversationId.Channel("Old", 0x42)).WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task ReleaseForChange_NeverThrows_WhenTheSendFails()
    {
        _access = RelayAccess.Approved;
        var s = await CreateAsync();
        _mqtt.Setup(m => m.SendRelayRequestAsync(It.IsAny<RelayRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("closed"));

        await s.ReleaseForChangeAsync(ConversationId.Channel("Old", 0x42));
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }
}
