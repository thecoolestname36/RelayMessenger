using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>What the app asks an admin for, what it is told, and what it keeps of that (docs/approvals-contract.md §4).</summary>
public class ApprovalsClientTests
{
    private readonly FakeRelayServices _services = new();
    private readonly MemoryStorage _storage = new();
    private readonly MeshIdentityService _identity;
    private readonly ChannelService _channels;
    private readonly NodeService _nodes = new(NullLogger<NodeService>.Instance);
    private readonly ConversationIds _ids;

    // What the server has, by service and conversation.
    private readonly Dictionary<(string What, string Id), ApprovalStatus> _server = new();

    private static readonly ConversationKey Chan = ConversationKey.ForChannel("Hikers");
    private static readonly string Psk = Convert.ToBase64String(Enumerable.Repeat((byte)5, 32).ToArray());
    private static readonly string Direct = TestIds.DirectSide("Hikers", Psk);
    private static readonly string Broadcast = TestIds.Channel("Hikers", Psk);

    public ApprovalsClientTests()
    {
        _identity = new MeshIdentityService(_storage, NullLogger<MeshIdentityService>.Instance);
        _channels = new ChannelService(_storage, NullLogger<ChannelService>.Instance);
        _identity.GetAsync().GetAwaiter().GetResult();
        _channels.SaveAsync([new ChannelConfig("Hikers", Psk)]).GetAwaiter().GetResult();
        _ids = new ConversationIds(_channels, _identity, _nodes, new ChannelKeyring());
        _services.Handle = (_, route, body) => route switch
        {
            ServicesRoutes.ApprovalStatus => (200, new ApprovalStatusResponse(((ApprovalStatusRequest)body!).Conversations
                .Select(c => _server.GetValueOrDefault((((ApprovalStatusRequest)body).What, c.Id)) ?? new ApprovalStatus(c.Id, ApprovalStates.None)).ToArray()), null),
            ServicesRoutes.ApprovalRequests => Pending((ApprovalRequestBody)body!),
            _ => (200, null, null),
        };
    }

    private (int, object?, string?) Pending(ApprovalRequestBody body)
    {
        var status = new ApprovalStatus(body.Conversations[0].Id, ApprovalStates.Pending, ByMe: true);
        _server[(body.What, status.Conversation)] = status;
        return (200, status, null);
    }

    private async Task<ApprovalsClient> Client()
    {
        var client = new ApprovalsClient(_services, _identity, _channels, _ids, _storage);
        await client.IdleAsync();
        return client;
    }

    private ApprovalRequestBody Asked() => (ApprovalRequestBody)_services.To(ServicesRoutes.ApprovalRequests).Last().Body!;

    [Fact]
    public async Task ARequest_NamesEverySideOfAChannel()
    {
        var client = await Client();

        // Only ever used Direct: the server does not learn the name.
        await client.AskAsync(ApprovalKinds.History, Chan);
        Assert.Equal([Direct], Asked().Conversations.Select(c => c.Id));
        Assert.Equal(_ids.ThumbprintOf(_channels.Find(Chan.Channel)!), Asked().Thumbprint); // which side it is, and nothing that says its name
        Assert.Null(Asked().Number);

        // Broadcast names both sides, each with its own certificate, and the number.
        await client.AskAsync(ApprovalKinds.Broadcast, Chan, number: 2);
        Assert.Equal([Direct, Broadcast], Asked().Conversations.Select(c => c.Id));
        Assert.Equal(2, Asked().Number);
        Assert.Null(Asked().PeerNode);
        Assert.All(Asked().Conversations, c => Assert.True(Certifies(c)));

        // Once it was on the air, every request names both.
        await _channels.SetNumberAsync("Hikers", 2);
        await client.AskAsync(ApprovalKinds.Notifications, Chan);
        Assert.Equal([Direct, Broadcast], Asked().Conversations.Select(c => c.Id));
        Assert.Null(Asked().Number);
    }

    private bool Certifies(ConversationProof proof)
    {
        Assert.True(KeyedConversationId.TryParse(proof.Id, out var id));
        return MembershipRule.IsMember(_identity.Current!.PublicKey, id, proof.Proof);
    }

    [Fact]
    public async Task TheStatusAndTheHubsNews_AreWhatItAnswers()
    {
        _server[(ApprovalKinds.Broadcast, Direct)] = new ApprovalStatus(Direct, ApprovalStates.Approved, Number: 3);
        var client = await Client();
        var changes = 0;
        client.Changed += () => changes++;
        await client.RefreshAsync();

        Assert.Equal(ApprovalState.Approved, client.Get(ApprovalKinds.Broadcast, Chan));
        Assert.Equal(3, client.NumberOf(Chan));
        Assert.Equal(ApprovalState.None, client.Get(ApprovalKinds.History, Chan));

        _server[(ApprovalKinds.Broadcast, Direct)] = new ApprovalStatus(Direct, ApprovalStates.Denied);
        _services.RaiseApprovalChanged(new ApprovalNews(ApprovalKinds.Broadcast, Direct, ApprovalStates.Denied));
        await client.IdleAsync();

        Assert.Equal(ApprovalState.Denied, client.Get(ApprovalKinds.Broadcast, Chan));
        Assert.Null(client.NumberOf(Chan));
        Assert.True(changes > 0);
    }

    [Fact]
    public async Task TheHub_WatchesEveryChannelsDirectSide_AndTheMessagesAskedAbout()
    {
        var client = await Client();
        await client.RefreshAsync();
        Assert.Equal([Direct], _services.Watched.Select(w => w.Id));

        var peer = TestIds.Learn(_nodes, 3);
        client.Get(ApprovalKinds.Notifications, ConversationKey.ForDirect(peer));
        await client.IdleAsync();

        Assert.Equal([Direct, _ids.Direct(peer)!.ToString()], _services.Watched.Select(w => w.Id));
    }

    [Fact]
    public async Task TheLastAnswers_CountWhileServicesAreDown_AlsoAfterAReload_ButNotForAnotherKeyOrAddress()
    {
        _server[(ApprovalKinds.Broadcast, Direct)] = new ApprovalStatus(Direct, ApprovalStates.Approved, Number: 3);
        var first = await Client();
        await first.RefreshAsync();
        await first.IdleAsync();

        _services.IsReachable = false;
        _services.Handle = (_, _, _) => (0, null, null);
        var reloaded = await Client();
        Assert.Equal(ApprovalState.Approved, reloaded.Get(ApprovalKinds.Broadcast, Chan));
        Assert.Equal(3, reloaded.NumberOf(Chan));
        Assert.Equal(ApprovalState.Unknown, reloaded.Get(ApprovalKinds.History, ConversationKey.ForChannel("Nobody")));

        var saved = _storage.Items[ApprovalsClient.StorageKey];
        using (var json = JsonDocument.Parse(saved))
            Assert.Equal("services.test", json.RootElement.GetProperty("Address").GetString());
        _storage.Items[ApprovalsClient.StorageKey] = saved.Replace("services.test", "other.test");
        Assert.Equal(ApprovalState.Unknown, (await Client()).Get(ApprovalKinds.Broadcast, Chan));

        _storage.Items[ApprovalsClient.StorageKey] = saved;
        var here = await Client();
        await _identity.RegenerateAsync();
        await here.IdleAsync();
        Assert.Equal(ApprovalState.Unknown, here.Get(ApprovalKinds.Broadcast, Chan));
    }

    [Fact]
    public async Task AMessagesBroadcast_IsApprovedOnlyForTheNodeTheAppWritesTo()
    {
        // A radio before firmware 2.8: its number does not follow from its key.
        const uint hardware = 0x00002601;
        var radio = TestIds.Identity(9);
        _nodes.RecordContact(hardware, radio.PublicKey, "Radio", "R", 1);
        var key = ConversationKey.ForDirect(hardware);
        var dm = _ids.For(key)!.ToString();
        var client = await Client();

        await client.AskAsync(ApprovalKinds.Broadcast, key);
        Assert.Equal("!00002601", Asked().PeerNode);
        Assert.Null(Asked().Number);

        // Approved for the key's own number only: this one can be asked for.
        _server[(ApprovalKinds.Broadcast, dm)] = new ApprovalStatus(dm, ApprovalStates.Approved);
        await client.RefreshAsync();
        Assert.Equal(ApprovalState.None, client.Get(ApprovalKinds.Broadcast, key));

        // News says nothing of a node number: the status is fetched.
        _server[(ApprovalKinds.Broadcast, dm)] = new ApprovalStatus(dm, ApprovalStates.Approved, PeerNode: "!00002601");
        _services.RaiseApprovalChanged(new ApprovalNews(ApprovalKinds.Broadcast, dm, ApprovalStates.Approved));
        await client.IdleAsync();
        Assert.Equal(ApprovalState.Approved, client.Get(ApprovalKinds.Broadcast, key));

        // A request for another number waits; what was approved goes on holding.
        _server[(ApprovalKinds.Broadcast, dm)] = new ApprovalStatus(dm, ApprovalStates.Pending, PeerNode: "!00002601");
        await client.RefreshAsync();
        Assert.Equal(ApprovalState.Approved, client.Get(ApprovalKinds.Broadcast, key));

        _server[(ApprovalKinds.Broadcast, dm)] = new ApprovalStatus(dm, ApprovalStates.Denied);
        await client.RefreshAsync();
        Assert.Equal(ApprovalState.Denied, client.Get(ApprovalKinds.Broadcast, key));
    }

    [Fact]
    public async Task WhatWasAsked_IsListedUntilItIsApproved_AndCanBeTakenBack()
    {
        var client = await Client();
        await client.AskAsync(ApprovalKinds.Broadcast, Chan, number: 4);

        var mine = Assert.Single(client.OwnRequests());
        Assert.Equal((ApprovalKinds.Broadcast, Chan, ApprovalState.Pending, true, 4),
            (mine.What, mine.Conversation, mine.View.State, mine.View.ByMe, mine.View.AskedNumber!.Value));

        _server[(ApprovalKinds.Broadcast, Direct)] = new ApprovalStatus(Direct, ApprovalStates.Denied);
        await client.RefreshAsync();
        Assert.Equal(ApprovalState.Denied, Assert.Single(client.OwnRequests()).View.State);

        _server[(ApprovalKinds.Broadcast, Direct)] = new ApprovalStatus(Direct, ApprovalStates.Approved, Number: 4);
        await client.RefreshAsync();
        Assert.Empty(client.OwnRequests());

        var inner = _services.Handle;
        await client.AskAsync(ApprovalKinds.History, Chan);
        _services.Handle = (m, r, b) => r == ServicesRoutes.ApprovalRequestsWithdraw ? (200, new ApprovalStatus(Direct, ApprovalStates.None), null) : inner(m, r, b);
        await client.WithdrawAsync(ApprovalKinds.History, Chan);
        Assert.Equal(new ApprovalBody(ApprovalKinds.History, Direct), _services.To(ServicesRoutes.ApprovalRequestsWithdraw).Single().Body);
        Assert.Empty(client.OwnRequests());
    }

    /// <summary>The hub tells both sides of a channel. Its Broadcast side is no conversation of its own here.</summary>
    [Fact]
    public async Task NewsOfAChannelsBroadcastSide_MakesNoSecondRequest_ButLetsHistoryJoinIt()
    {
        var client = await Client();
        await _channels.SetNumberAsync("Hikers", 2);
        await client.AskAsync(ApprovalKinds.History, Chan);
        var joined = new List<string>();
        client.HistoryChanged += ids => joined.AddRange(ids);
        var calls = _services.To(ServicesRoutes.ApprovalStatus).Count();

        _services.RaiseApprovalChanged(new ApprovalNews(ApprovalKinds.History, Broadcast, ApprovalStates.Pending));
        await client.IdleAsync();

        Assert.Single(client.OwnRequests());
        Assert.Equal([Broadcast], joined);
        Assert.Equal(calls, _services.To(ServicesRoutes.ApprovalStatus).Count());
    }

    [Fact]
    public async Task ARefusedRequest_IsAWordForTheUser()
    {
        var client = await Client();
        _services.Handle = (_, _, _) => (409, null, ServicesErrors.NameTaken);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.AskAsync(ApprovalKinds.History, Chan));

        Assert.Contains("already has history", error.Message);
        Assert.Empty(client.OwnRequests());
    }

    [Fact]
    public async Task EitherPersonEndsAMessagesHistory()
    {
        var key = ConversationKey.ForDirect(TestIds.Learn(_nodes, 3));
        var dm = _ids.For(key)!.ToString();
        _server[(ApprovalKinds.History, dm)] = new ApprovalStatus(dm, ApprovalStates.Approved);
        var client = await Client();
        client.Get(ApprovalKinds.History, key);
        await client.IdleAsync();
        var told = new List<string>();
        client.HistoryChanged += told.AddRange;
        var inner = _services.Handle;
        _services.Handle = (m, r, b) => r == ServicesRoutes.ApprovalEnd ? (200, new ApprovalStatus(dm, ApprovalStates.None), null) : inner(m, r, b);

        await client.EndHistoryAsync(key);

        Assert.Equal(new ApprovalBody(ApprovalKinds.History, dm), _services.To(ServicesRoutes.ApprovalEnd).Single().Body);
        Assert.Equal(ApprovalState.None, client.Get(ApprovalKinds.History, key));
        Assert.Equal([dm], told); // History is asked what it still holds
    }

    [Fact]
    public async Task AnAdminPreApproves_AChannelTheyNeedNotHave_ByItsNameAndKey()
    {
        var client = await Client();
        var psk = Convert.ToBase64String(Enumerable.Repeat((byte)7, 16).ToArray());

        await client.PreApproveAsync("Ridge", psk, [ApprovalKinds.Broadcast, ApprovalKinds.History], 3);

        var asked = _services.To(ServicesRoutes.ApprovalRequests).Select(c => (ApprovalRequestBody)c.Body!).ToList();
        Assert.Equal([ApprovalKinds.Broadcast, ApprovalKinds.History], asked.Select(a => a.What));
        Assert.Equal([TestIds.DirectSide("Ridge", psk), TestIds.Channel("Ridge", psk)], asked[0].Conversations.Select(c => c.Id));
        Assert.Equal(3, asked[0].Number);
        Assert.Equal([TestIds.DirectSide("Ridge", psk)], asked[1].Conversations.Select(c => c.Id)); // never on the air: no name for history
        Assert.Equal([null, _ids.ThumbprintOf(new ChannelConfig("Ridge", psk))], asked.Select(a => a.Thumbprint)); // but which side it is
        Assert.All(asked.SelectMany(a => a.Conversations), c => Assert.True(Certifies(c)));
        Assert.DoesNotContain(psk, JsonSerializer.Serialize(asked));

        // No key: the Broadcast side has nothing to prove.
        await client.PreApproveAsync("Open", "", [ApprovalKinds.Broadcast], 1);
        Assert.Equal([true, false], Asked().Conversations.Select(c => c.Proof is not null));
    }

    [Fact]
    public async Task AnAdminsAnswer_NamesWhatTheAdminWasShown()
    {
        var client = await Client();
        var request = new PendingApproval(ApprovalKinds.History, [Direct], "key", "!00000001", "Ann", AtMs: 11, false);
        var no = new ApprovalDecision(ApprovalKinds.History, [Direct], false, "!00000002", AtMs: 22, false);

        await client.ApproveAsync(request);
        await client.DenyAsync(request);
        await client.ApproveAsync(no);
        await client.TakeBackAsync(no with { Approved = true });
        await client.ForgetAsync(no);

        long?[] Sent(string route) => _services.To(route).Select(c => ((ApprovalBody)c.Body!).AtMs).ToArray();
        Assert.Equal([11L, 22L], Sent(ServicesRoutes.ApprovalsAdminApprove));
        Assert.Equal([11L], Sent(ServicesRoutes.ApprovalsAdminDeny));
        Assert.Equal([null], Sent(ServicesRoutes.ApprovalsAdminWithdraw));
        Assert.Equal([22L], Sent(ServicesRoutes.ApprovalsAdminForget));
    }

    [Fact]
    public async Task AServerWithoutApprovals_OffersNone()
    {
        _services.Handle = (_, _, _) => (404, null, null);
        var client = await Client();
        await client.RefreshAsync();
        Assert.False(client.IsOffered);
    }

    [Fact]
    public async Task WithoutRelayServices_NothingIsAskedOrKnown()
    {
        _services.IsAvailable = false;
        var client = await Client();
        await client.RefreshAsync();
        client.Follow([Direct]);

        Assert.Equal(ApprovalState.Unknown, client.Get(ApprovalKinds.Broadcast, Chan));
        Assert.Null(client.NumberOf(Chan));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.AskAsync(ApprovalKinds.Broadcast, Chan, 1));
        Assert.Empty(_services.Calls);
        Assert.Empty(_services.Watched);
    }

    private sealed class MemoryStorage : IStorageInterop
    {
        public Dictionary<string, string> Items { get; } = [];
        public Task<string?> GetItemAsync(string key) { lock (Items) return Task.FromResult(Items.GetValueOrDefault(key)); }
        public Task SetItemAsync(string key, string value) { lock (Items) Items[key] = value; return Task.CompletedTask; }
    }
}
