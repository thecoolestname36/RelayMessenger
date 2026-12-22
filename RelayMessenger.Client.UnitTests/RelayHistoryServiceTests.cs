using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The per-user side of history over REST: leases, access requests, admin, the load switch.</summary>
public class RelayHistoryServiceTests
{
    private readonly FakeRelayServices _services = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly Dictionary<string, string> _store = new();
    private readonly MeshIdentityService _identity;
    private readonly ChannelService _channels;
    private readonly NodeService _nodes = new(NullLogger<NodeService>.Instance);
    private readonly ConversationIds _ids;
    private readonly RelayHistoryService _history;

    public RelayHistoryServiceTests()
    {
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => _store.GetValueOrDefault(k));
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { _store[k] = v; return Task.CompletedTask; });
        _identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        _channels = TestChannels.WithLongFast(_storage.Object);
        _channels.EnsureLoadedAsync().GetAwaiter().GetResult();
        _identity.GetAsync().GetAwaiter().GetResult();
        _ids = new ConversationIds(_channels, _identity, _nodes, new ChannelKeyring());
        _history = new RelayHistoryService(_services, new Mock<IMqttService>().Object, _channels, _identity, _ids, _storage.Object, NullLogger<RelayHistoryService>.Instance);
    }

    private static ConversationKey Chan => ConversationKey.ForChannel("LongFast");
    private string ChanId => _history.KeyedIdFor(Chan)!.ToString();

    [Fact]
    public void Access_FollowsServices()
    {
        Assert.False(_history.CanLease);
        _services.Access = ServicesAccess.Approved;
        Assert.True(_history.CanLease);
        _services.Access = ServicesAccess.Admin;
        Assert.True(_history.IsAdmin);
    }

    [Fact]
    public void AChannelIsKnownByItsNameHashAndKey()
    {
        var id = _history.KeyedIdFor(Chan)!;
        Assert.Equal("LongFast", id.ChannelName);
        Assert.Equal(Client.Services.Mesh.ChannelSigner.ConversationId("LongFast", Client.Services.Mesh.MeshCrypto.ExpandPsk("AQ==")), id);
        Assert.Equal(id.Bucket, _history.ConversationIdFor(Chan));
    }

    [Fact]
    public async Task AddLease_PostsTheKeyedId_AndPassesTheStatusOn()
    {
        var status = new HistoryStatus(ChanId, true, false, true);
        _services.Handle = (_, _, _) => (200, status, null);
        HistoryStatus? answered = null;
        _history.StatusAnswered += s => answered = s;

        var r = await _history.AddLeaseAsync(Chan);

        Assert.True(r.Ok);
        var call = _services.To(ServicesRoutes.HistoryLeases).Single();
        Assert.Equal(HttpMethod.Post, call.Method);
        Assert.Equal(ChanId, ((LeaseBody)call.Body!).Conversation);
        Assert.NotNull(((LeaseBody)call.Body!).Proof); // a channel's lease carries this identity's certificate
        Assert.Equal(status, answered);
    }

    [Theory]
    [InlineData(ServicesErrors.NameTaken)]
    [InlineData(ServicesErrors.Keyless)]
    [InlineData(ServicesErrors.Forbidden)]
    public async Task AFailedLease_CarriesTheProblemCodeUnchanged(string code)
    {
        _services.Handle = (_, _, _) => (409, null, code);
        var r = await _history.AddLeaseAsync(Chan);
        Assert.False(r.Ok);
        Assert.Equal(code, r.Error);
    }

    [Fact]
    public async Task UnreachableServices_ReadAsNotConnected()
    {
        _services.Handle = (_, _, _) => (0, null, null);
        Assert.Equal("not-connected", (await _history.AddLeaseAsync(Chan)).Error);
    }

    [Fact]
    public async Task RemoveLease_DeletesTheEscapedConversation()
    {
        _services.Handle = (_, _, _) => (200, new HistoryStatus(ChanId, false, false), null);
        await _history.RemoveLeaseAsync(Chan);
        var call = _services.Calls.Single();
        Assert.Equal(HttpMethod.Delete, call.Method);
        Assert.Equal(ServicesRoutes.WithConversation(ServicesRoutes.HistoryLease, ChanId), call.Route);
    }

    [Fact]
    public async Task RemoveAllLeases_ReturnsTheCount()
    {
        _services.Handle = (_, _, _) => (200, new CountResponse(3), null);
        var r = await _history.RemoveAllLeasesAsync();
        Assert.Equal(3, r.Value);
    }

    [Fact]
    public async Task ChangeThenRelease_ReleasesTheOldKeyedConversation_AfterTheChange()
    {
        _services.Access = ServicesAccess.Approved;
        _services.Handle = (_, _, _) => (200, new HistoryStatus(ChanId, false, false), null);
        var ending = _history.ConversationIdFor(Chan)!;
        var oldId = ChanId;
        var order = new List<string>();

        await _history.ChangeThenReleaseAsync([ending], () => { order.Add("change"); return Task.CompletedTask; });

        Assert.Equal(ServicesRoutes.WithConversation(ServicesRoutes.HistoryLease, oldId), _services.Calls.Single().Route);
        Assert.Equal(["change"], order);
    }

    [Fact]
    public async Task RequestAccess_FilesTheRequest_RemembersTheChat_AndAsksForTheStatus()
    {
        _services.Handle = (_, _, _) => (200, new AccessMeResponse("anonymous", new AccessRequestState("pending", "history", "x")), null);
        string? stale = null;
        _history.StatusStale += c => stale = c;

        var r = await _history.RequestAccessAsync(Chan);

        Assert.True(r.Ok);
        var body = (AccessRequestBody)_services.To(ServicesRoutes.AccessRequests).Single().Body!;
        Assert.Equal(ServicesModules.History, body.Module);
        Assert.Equal(ChanId, body.Subject);
        Assert.NotNull(body.Proof);
        Assert.Equal(ChanId, stale);
        Assert.Contains(ChanId, _store[RelayHistoryService.AskedKey]);
    }

    [Fact]
    public async Task Approval_AddsTheLeasesOfEveryAskedChat_WhenAccessFirstShowsApproved()
    {
        _services.Handle = (_, route, _) => route == ServicesRoutes.AccessRequests
            ? (200, new AccessMeResponse("anonymous"), null)
            : (200, new HistoryStatus(ChanId, true, false, true), null);
        await _history.RequestAccessAsync(Chan);
        await _history.RequestAccessAsync(ConversationKey.ForDirect(TestIds.Learn(_nodes, 42)));
        IReadOnlyList<string>? added = null;
        _history.AskedLeasesAdded += a => added = a;

        _services.Access = ServicesAccess.Approved; // the app was closed at approval: /access/me now says approved
        _services.RaiseOnChanged();
        for (var i = 0; i < 200 && added is null; i++) await Task.Delay(10);

        Assert.NotNull(added);
        Assert.Equal(2, _services.To(ServicesRoutes.HistoryLeases).Count);
        Assert.Equal("[]", _store[RelayHistoryService.AskedKey]); // forgotten once added
    }

    [Fact]
    public async Task AnApproval_ThatComesAsTheConnectionGoes_AddsTheLeasesOnceItIsBack()
    {
        var down = false;
        _services.Handle = (_, route, _) => route == ServicesRoutes.AccessRequests ? (200, new AccessMeResponse("anonymous"), null)
            : down ? (0, null, null) : (200, new HistoryStatus(ChanId, true, false, true), null);
        await _history.RequestAccessAsync(Chan);
        down = true;
        _services.Access = ServicesAccess.Approved;
        _services.RaiseOnChanged();
        for (var i = 0; i < 200 && _services.To(ServicesRoutes.HistoryLeases).Count == 0; i++) await Task.Delay(10);
        Assert.Contains(ChanId, _store[RelayHistoryService.AskedKey]); // still remembered

        down = false;
        _services.RaiseReconnected();
        for (var i = 0; i < 200 && _store[RelayHistoryService.AskedKey] != "[]"; i++) await Task.Delay(10);
        Assert.Equal("[]", _store[RelayHistoryService.AskedKey]);
        Assert.Equal(2, _services.To(ServicesRoutes.HistoryLeases).Count);
    }

    [Fact]
    public async Task AccessChanged_AddsTheAskedLeases_AndAsksForEveryStatus()
    {
        _services.Handle = (_, route, _) => route == ServicesRoutes.AccessRequests
            ? (200, new AccessMeResponse("anonymous"), null)
            : (200, new HistoryStatus(ChanId, true, false, true), null);
        await _history.RequestAccessAsync(Chan);
        var stale = new List<string>();
        _history.StatusStale += stale.Add;
        _services.Access = ServicesAccess.Approved;

        _services.RaiseAccessChanged();
        for (var i = 0; i < 200 && _services.To(ServicesRoutes.HistoryLeases).Count == 0; i++) await Task.Delay(10);

        Assert.Single(_services.To(ServicesRoutes.HistoryLeases));
        Assert.Contains("*", stale);
    }

    [Fact]
    public void AnAdminsKeep_SendsTheRequestersKeyAndCertificate()
    {
        var channel = _channels.Channels[0];
        var id = _history.KeyedIdFor(Chan)!;
        // A member's request, as the admin gets it: their key (base64) and their certificate for the channel.
        var requester = TestIds.Identity(8);
        var certificate = Convert.ToBase64String(ChannelSigner.SignMember(ChannelSigner.Derive(channel.Key)!, requester.PublicKey, channel.Name));
        var requesterKey = Convert.ToBase64String(requester.PublicKey);
        var request = new PendingAccessRequest(requesterKey, "!00000001", "Ann", "history", id.ToString(), 5, false, certificate);

        var keep = RelayHistoryService.KeepBodyFor(request)!;

        Assert.Equal(id.ToString(), keep.Conversation);
        Assert.Equal(requesterKey, keep.MemberKey);
        Assert.Equal(certificate, keep.Proof);
        Assert.True(ChannelSignature.VerifyMember(ChannelSigner.Derive(channel.Key)!.PublicKey, Convert.FromBase64String(keep.MemberKey), channel.Name, Convert.FromBase64String(keep.Proof)));
    }

    [Fact]
    public void AnAdminsKeep_OfAChannelTheyAreIn_SendsTheirOwnKeyAndCertificate()
    {
        var id = _history.KeyedIdFor(Chan)!;

        var keep = _history.OwnKeepBody(id.ToString())!;

        Assert.Equal(id.ToString(), keep.Conversation);
        Assert.Equal(Convert.ToBase64String(_identity.Current!.PublicKey), keep.MemberKey);
        Assert.Equal(_ids.CertificateOf(_channels.Channels[0]), keep.Proof);
    }

    [Fact]
    public void ARequestWithoutACertificate_CannotBeKept()
    {
        Assert.Null(RelayHistoryService.KeepBodyFor(new PendingAccessRequest("k", "!00000001", "Ann", "history", ChanId, 5, false)));
    }

    [Fact]
    public void AdminChanged_IsForwarded()
    {
        var seen = new List<int>();
        _history.AdminRequestsChanged += seen.Add;
        _services.RaiseAdminChanged(4);
        Assert.Equal([4], seen);
    }

    [Fact]
    public async Task WithdrawForReinstall_IsSkipped_ForAnAnonymousIdentity()
    {
        Assert.True((await _history.WithdrawForReinstallAsync()).Ok);
        Assert.Empty(_services.Calls);
    }
}
