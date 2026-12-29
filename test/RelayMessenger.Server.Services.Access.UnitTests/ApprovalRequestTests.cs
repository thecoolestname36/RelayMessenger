using System.Net;
using RelayMessenger.Shared.Services;
using RelayMessenger.Server.Services.Access.Services;
using static RelayMessenger.Shared.Services.ApprovalKinds;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>What a member does (docs/approvals-contract.md §4): ask, see how far it is, take the request back, end a message's history.</summary>
public class ApprovalRequestTests
{
    private static readonly TestChannel Hikers = new("Hikers");
    private static readonly TestIdentity Admin = new();

    [Fact]
    public async Task ARequest_IsPendingForEveryMember_AndByMeForWhoAsked()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var bob = await host.AsAsync();

        Assert.Equal(new ApprovalStatus(Hikers.Direct, ApprovalStates.Pending, ByMe: true), await ann.AskAsync(History, [Hikers.DirectProof(ann.Identity)], label: "Ann"));

        Assert.Equal([new ApprovalStatus(Hikers.Direct, ApprovalStates.Pending)], await bob.StatusAsync(History, Hikers.DirectProof(bob.Identity)));
        Assert.Equal(ApprovalStates.None, await ann.StateAsync(Notifications, Hikers.DirectProof(ann.Identity))); // each service on its own
        Assert.Equal(ApprovalStates.None, await ann.StateAsync(Broadcast, Hikers.DirectProof(ann.Identity)));
        Assert.False(await host.Approvals.IsApprovedAsync(History, Id(Hikers.Direct)));
        Assert.False(File.Exists(host.StateFile)); // a request is in memory only
    }

    [Fact]
    public async Task AskingAgain_ChangesNothing_WhoeverAsks()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var bob = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await ann.AskAsync(Broadcast, Hikers.BothSides(ann.Identity), 3, "Ann");
        host.Notifier.Clear();

        Assert.True((await ann.AskAsync(Broadcast, Hikers.BothSides(ann.Identity), 4, "Other")).ByMe);
        Assert.Equal(new ApprovalStatus(Hikers.Direct, ApprovalStates.Pending), await bob.AskAsync(Broadcast, Hikers.BothSides(bob.Identity), 5, "Bob"));

        var request = Assert.Single((await boss.OverviewAsync()).Requests);
        Assert.Equal((ann.Identity.Key, "Ann", 3), (request.Key, request.Label, request.Number));
        Assert.Empty(host.Notifier.ApprovalChanged);
        Assert.Empty(host.Notifier.AdminChanged);

        await boss.ApproveAsync(Broadcast, Hikers.Direct);
        Assert.Equal(new ApprovalStatus(Hikers.Direct, ApprovalStates.Approved, 3), await bob.AskAsync(Broadcast, Hikers.BothSides(bob.Identity), 5));
        Assert.Empty((await boss.OverviewAsync()).Requests);
    }

    [Fact]
    public async Task OnlyAMember_Requests()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var bob = new TestIdentity();
        var carol = new TestIdentity();
        var ridge = new TestChannel("Ridge");

        ConversationProof[] notHers =
        [
            new(Hikers.Direct),                                                     // no certificate
            Hikers.DirectProof(bob),                                                // somebody else's
            new(Hikers.Direct, ridge.DirectProof(ann.Identity).Proof),              // another channel's
            new(Hikers.Direct, Hikers.BroadcastProof(ann.Identity).Proof),          // the other side's
            new(KeyedConversationId.Direct(bob.PublicKey, carol.PublicKey).ToString()), // a message between two others
        ];
        foreach (var entry in notHers) Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await ann.TryAskAsync(History, [entry])));
        // Both sides have to be hers.
        ConversationProof[] notHersEither =
        [
            ridge.BroadcastProof(bob),
            new(Hikers.Broadcast),
            new(Hikers.Broadcast, Hikers.DirectProof(ann.Identity).Proof),
            new(KeyedConversationId.Channel("Open", 0x42, ChannelKeyId.Keyless).ToString()), // a hash that is not the name's: some channel that has a key
        ];
        foreach (var entry in notHersEither) Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await ann.TryAskAsync(History, [Hikers.DirectProof(ann.Identity), entry])));
        Assert.Equal((401, ServicesErrors.NotProven), await TestHost.ErrorOf(await host.Client.PostAsync(ServicesRoutes.ApprovalRequests, null)));
        Assert.Empty((await (await host.AsAsync(Admin)).OverviewAsync()).Requests);
    }

    [Fact]
    public async Task ARequest_NamesOneConversation()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var me = ann.Identity;
        var ridge = new TestChannel("Ridge");
        var message = ann.With(new TestIdentity());
        ConversationProof[][] wrong =
        [
            [], [new("junk")], [null!], [Hikers.DirectProof(me), null!],
            [message, message],
            [message, Hikers.BroadcastProof(me)],
            [Hikers.DirectProof(me), message],
            [Hikers.DirectProof(me), ridge.DirectProof(me)],
            [Hikers.BroadcastProof(me), ridge.BroadcastProof(me)],
            [Hikers.DirectProof(me), Hikers.BroadcastProof(me), ridge.DirectProof(me)],
        ];
        foreach (var sides in wrong) Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await ann.TryAskAsync(History, sides)));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await ann.TryAskAsync("mail", [message])));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await ann.TryAskAsync(History, [message], label: new string('x', ServicesLimits.MaxLabelLength + 1))));
        Assert.Empty((await (await host.AsAsync(Admin)).OverviewAsync()).Requests);
    }

    [Fact]
    public async Task AChannelsBroadcast_NeedsItsBroadcastSide_AndANumber_AndNothingElseHasOne()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var me = ann.Identity;
        var message = ann.With(new TestIdentity());
        (string What, ConversationProof[] Sides, int? Number)[] wrong =
        [
            (Broadcast, Hikers.BothSides(me), null),
            (Broadcast, Hikers.BothSides(me), -1),
            (Broadcast, Hikers.BothSides(me), 8),
            (Broadcast, [Hikers.DirectProof(me)], 1), // the relay asks by name and hash, which only the Broadcast side has
            (Broadcast, [Hikers.BroadcastProof(me)], 1), // and a channel goes by its Direct side
            (Broadcast, [message], 1),
            (History, Hikers.BothSides(me), 1),
            (Notifications, [message], 0),
        ];
        foreach (var (what, sides, number) in wrong) Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await ann.TryAskAsync(what, sides, number)));

        Assert.Equal(ApprovalStates.Pending, (await ann.AskAsync(Broadcast, Hikers.BothSides(me), 0)).State); // 0 is a number
        Assert.Equal(ApprovalStates.Pending, (await ann.AskAsync(Broadcast, new TestChannel("Ridge").BothSides(me), 7)).State);
        Assert.Equal(ApprovalStates.Pending, (await ann.AskAsync(Broadcast, [message])).State);
    }

    [Fact]
    public async Task TheAdmin_SeesWhoAsksForWhat_WithACleanLabel_AndWhetherTheKeyIsAPublicOne()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        var longFast = new TestChannel("LongFast", Convert.FromHexString("d4f1bb3a20290759f0bcffabcf4e6901"));
        var message = ann.With(new TestIdentity());

        await ann.AskAsync(Broadcast, [longFast.BroadcastProof(ann.Identity), longFast.DirectProof(ann.Identity)], 2, "  A\u0001nn ");
        await ann.AskAsync(History, [longFast.DirectProof(ann.Identity)]);
        await ann.AskAsync(History, [message]);

        var requests = (await boss.OverviewAsync()).Requests;
        Assert.Equal([Broadcast, History, History], requests.Select(r => r.What)); // oldest first
        Assert.Equal((ann.Identity.Key, "!" + ann.Identity.Node.ToString("x8"), "Ann", 2), (requests[0].Key, requests[0].Node, requests[0].Label, requests[0].Number));
        Assert.Equal([longFast.Direct, longFast.Broadcast], requests[0].Conversations); // the Direct side first, however it was asked
        Assert.True(requests[0].PublicKey);
        Assert.Equal([longFast.Direct], requests[1].Conversations);
        Assert.False(requests[1].PublicKey); // not known from the Direct side
        Assert.Equal([message.Id], requests[2].Conversations);
        Assert.Null(requests[2].Number);
    }

    [Fact]
    public void ALabel_IsCutToItsLimit()
    {
        var label = OpenRequest.CleanLabel("  A\u0001nn " + new string('x', 60));
        Assert.Equal(ServicesLimits.MaxLabelLength, label.Length);
        Assert.StartsWith("Ann", label);
        Assert.Equal("", OpenRequest.CleanLabel(null));
    }

    [Fact]
    public async Task OnePerson_HasAtMostTenOpenRequests()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        for (var i = 0; i < 10; i++) await ann.AskAsync(History, [ann.With(new TestIdentity())]);
        var one = ann.With(new TestIdentity());
        Assert.Equal((429, ServicesErrors.Busy), await TestHost.ErrorOf(await ann.TryAskAsync(History, [one])));

        var bob = await host.AsAsync();
        Assert.Equal(ApprovalStates.Pending, (await bob.AskAsync(History, [bob.With(new TestIdentity())])).State); // others are not held up
        var requests = (await (await host.AsAsync(Admin)).OverviewAsync()).Requests;
        await ann.WithdrawAsync(History, requests[0].Conversations[0]);
        Assert.Equal(ApprovalStates.Pending, (await ann.AskAsync(History, [one])).State);
    }

    [Fact]
    public async Task TheList_IsCapped_ForEverybody_ButNotForAnAdmin()
    {
        await using var host = await TestHost.StartAsync([Admin], maxRequests: 2);
        var (ann, bob, carol) = (await host.AsAsync(), await host.AsAsync(), await host.AsAsync());
        await ann.AskAsync(History, [Hikers.DirectProof(ann.Identity)]);
        await bob.AskAsync(Notifications, [Hikers.DirectProof(bob.Identity)]);
        Assert.Equal((429, ServicesErrors.Busy), await TestHost.ErrorOf(await carol.TryAskAsync(History, [carol.With(new TestIdentity())])));
        Assert.Equal(ApprovalStates.Pending, (await carol.AskAsync(History, [Hikers.DirectProof(carol.Identity)])).State); // open already
        var boss = await host.AsAsync(Admin);
        Assert.Equal(ApprovalStates.Approved, (await boss.AskAsync(History, [boss.With(new TestIdentity())])).State);
    }

    [Fact]
    public async Task TheStatus_OfAConversationTheCallerIsNotIn_IsNotTold()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var eve = await host.AsAsync();
        var bob = new TestIdentity();
        await ann.AskAsync(History, Hikers.BothSides(ann.Identity));
        await ann.AskAsync(History, [ann.With(bob)]);

        Assert.Empty(await eve.StatusAsync(History, new(Hikers.Direct), Hikers.DirectProof(ann.Identity), new(Hikers.Broadcast), ann.With(bob), new("junk"), null!));
        // Only what she is in, in the order asked.
        var hers = eve.With(bob);
        Assert.Equal([hers.Id, Hikers.Direct], (await eve.StatusAsync(History, hers, ann.With(bob), Hikers.DirectProof(eve.Identity))).Select(s => s.Conversation));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await eve.PostAsync(ServicesRoutes.ApprovalStatus, new ApprovalStatusRequest("mail", [hers]))));
    }

    [Fact]
    public async Task WhoAsked_TakesTheRequestBack_AndNobodyElse()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var bob = await host.AsAsync();
        await ann.AskBroadcastAsync(Hikers);

        // Bob is a member too. He gets the answer he would get if there were no request: a stranger learns nothing here.
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await bob.WithdrawAsync(Broadcast, Hikers.Direct)));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await ann.WithdrawAsync(History, Hikers.Direct)));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await ann.WithdrawAsync(Broadcast, "junk")));
        Assert.Equal(ApprovalStates.Pending, await bob.StateAsync(Broadcast, Hikers.DirectProof(bob.Identity)));

        Assert.Equal(HttpStatusCode.OK, (await ann.WithdrawAsync(Broadcast, Hikers.Broadcast)).StatusCode); // any id of the channel names it
        Assert.Equal([ApprovalStates.None, ApprovalStates.None], (await bob.StatusAsync(Broadcast, Hikers.BothSides(bob.Identity))).Select(s => s.State));
        Assert.Equal(ApprovalStates.Pending, (await bob.AskBroadcastAsync(Hikers)).State);
    }

    [Fact]
    public async Task WithdrawingARequest_DoesNotLiftAnEarlierNo()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        await ann.AskAsync(History, [Hikers.DirectProof(ann.Identity)]);
        await (await host.AsAsync(Admin)).DenyAsync(History, Hikers.Direct);
        Assert.Equal(ApprovalStates.Pending, (await ann.AskAsync(History, [Hikers.DirectProof(ann.Identity)])).State);
        await ann.WithdrawAsync(History, Hikers.Direct);
        Assert.Equal(ApprovalStates.Denied, await ann.StateAsync(History, Hikers.DirectProof(ann.Identity)));
    }

    [Fact]
    public async Task EitherOfTheTwo_EndsAMessagesHistory_WhichIsNoDenial()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var bob = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        var message = ann.With(bob.Identity);
        await ann.AskAsync(History, [message]);
        await boss.ApproveAsync(History, message.Id);

        // Not for anybody else, an admin's own way is another one.
        Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await (await host.AsAsync()).EndAsync(message.Id)));
        Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await boss.EndAsync(message.Id)));
        Assert.True(await host.Approvals.IsApprovedAsync(History, Id(message.Id)));
        Assert.Empty(host.Rule.Gone);

        Assert.Equal(HttpStatusCode.OK, (await bob.EndAsync(message.Id)).StatusCode); // the one who did not ask
        Assert.False(await host.Approvals.IsApprovedAsync(History, Id(message.Id)));
        Assert.Equal([(History, message.Id)], host.Rule.Gone.Select(g => (g.What, Assert.Single(g.Sides)))); // what was stored goes
        Assert.Equal(ApprovalStates.None, await ann.StateAsync(History, message));
        Assert.Empty((await boss.OverviewAsync()).Decisions);
        Assert.Equal(HttpStatusCode.OK, (await ann.EndAsync(message.Id)).StatusCode); // both did it at once
        Assert.Single(host.Rule.Gone);

        Assert.Equal(ApprovalStates.Pending, (await ann.AskAsync(History, [message])).State); // a new request, and a new answer
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await boss.TryTakeBackAsync(History, message.Id)));
    }

    [Fact]
    public async Task OnlyAMessagesHistory_CanBeEnded_AndAnAdminsNoStays()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await ann.AskAsync(History, Hikers.BothSides(ann.Identity));
        await boss.ApproveAsync(History, Hikers.Direct);
        Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await ann.EndAsync(Hikers.Direct)));
        Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await ann.EndAsync(Hikers.Broadcast)));
        Assert.True(await host.Approvals.IsApprovedAsync(History, Id(Hikers.Direct)));

        var message = ann.With(new TestIdentity());
        foreach (var what in new[] { Broadcast, Notifications, "mail" })
            Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await ann.EndAsync(message.Id, what)));

        await ann.AskAsync(History, [message]);
        await boss.DenyAsync(History, message.Id);
        await ann.EndAsync(message.Id);
        Assert.Equal(ApprovalStates.Denied, await ann.StateAsync(History, message)); // or ending would be a way around the no
    }

    private static KeyedConversationId Id(string text) => KeyedConversationId.TryParse(text, out var id) ? id : throw new ArgumentException(text);
}
