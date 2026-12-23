using System.Net;
using RelayMessenger.Shared.Services;
using static RelayMessenger.Shared.Services.ApprovalKinds;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>
/// A channel has two ids, one for each side (docs/conversation-modes-plan.md §6). An approved request that names both says that they are one
/// channel, for every service; nothing less does.
/// </summary>
public class ChannelSidesTests
{
    private static readonly TestIdentity Admin = new();
    private readonly TestChannel _hikers = new("Hikers");
    private readonly TestChannel _ridge = new("Ridge");

    [Fact]
    public async Task AnApproval_HoldsForBothSides()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        await ann.AskAsync(History, _hikers.BothSides(ann.Identity));
        await (await host.AsAsync(Admin)).ApproveAsync(History, _hikers.Broadcast);
        Assert.True(await IsApproved(host, History, _hikers.Direct));
        Assert.True(await IsApproved(host, History, _hikers.Broadcast));
        Assert.Equal([ApprovalStates.Approved, ApprovalStates.Approved], (await ann.StatusAsync(History, _hikers.BothSides(ann.Identity))).Select(s => s.State));
    }

    [Fact]
    public async Task TheRequestForBroadcast_AddsTheSecondSide_ToWhatWasApprovedBefore_AndNothingElse()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await ann.AskAsync(History, [_hikers.DirectProof(ann.Identity)]); // used Direct only: the server does not learn its name
        var history = Assert.Single((await boss.ApproveAsync(History, _hikers.Direct)).Decisions);
        Assert.False(await IsApproved(host, History, _hikers.Broadcast));

        // The request alone changes nothing, only the yes to it.
        await ann.AskBroadcastAsync(_hikers, 3);
        Assert.False(await IsApproved(host, History, _hikers.Broadcast));
        host.Notifier.Clear();
        host.Rule.Checked.Clear();
        await boss.ApproveAsync(Broadcast, _hikers.Direct);

        Assert.True(await IsApproved(host, History, _hikers.Broadcast));
        Assert.True(await IsApproved(host, History, _hikers.Direct));
        Assert.False(await IsApproved(host, Notifications, _hikers.Direct)); // the yes is to Broadcast and nothing else
        Assert.False(await IsApproved(host, Notifications, _hikers.Broadcast));
        var decision = Assert.Single((await boss.OverviewAsync()).Decisions, d => d.What == History);
        Assert.Equal([_hikers.Direct, _hikers.Broadcast], decision.Conversations);
        Assert.Equal((history.By, history.AtMs, null), (decision.By, decision.AtMs, decision.Number)); // still the answer it was
        Assert.Contains((History, true), host.Rule.Checked.Select(c => (c.What, c.Sides.Contains(_hikers.Broadcast)))); // the module had its say
        Assert.Contains(host.Notifier.ApprovalChanged, n => n.News == new ApprovalNews(History, _hikers.Broadcast, ApprovalStates.Approved)); // told to that side

        // Taking Broadcast back does not touch it.
        await boss.TakeBackAsync(Broadcast, _hikers.Direct);
        Assert.True(await IsApproved(host, History, _hikers.Broadcast));
        Assert.DoesNotContain(host.Rule.Gone, g => g.What == History);

        // And taking it back takes it from both.
        await boss.TakeBackAsync(History, _hikers.Direct);
        Assert.False(await IsApproved(host, History, _hikers.Broadcast));
        Assert.Equal([_hikers.Direct, _hikers.Broadcast], Assert.Single(host.Rule.Gone, g => g.What == History).Sides);
    }

    [Fact]
    public async Task AModule_ThatRefusesTheAddedSide_RefusesTheRequest()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await boss.AskAsync(History, [_hikers.DirectProof(Admin)]);

        // Another key's history is stored under this name and hash.
        host.Rule.Refuse = (what, sides) => what == History && sides.Contains(_hikers.Broadcast) ? ServicesErrors.NameTaken : null;
        Assert.Equal((409, ServicesErrors.NameTaken), await TestHost.ErrorOf(await ann.TryAskAsync(Broadcast, _hikers.BothSides(ann.Identity), 1)));
        Assert.Equal((409, ServicesErrors.NameTaken), await TestHost.ErrorOf(await boss.TryAskAsync(Broadcast, _hikers.BothSides(Admin), 1)));

        // Or it came to be so while the request was open.
        host.Rule.Refuse = (_, _) => null;
        await ann.AskBroadcastAsync(_hikers);
        host.Rule.Refuse = (what, sides) => what == History && sides.Contains(_hikers.Broadcast) ? ServicesErrors.NameTaken : null;
        Assert.Equal((409, ServicesErrors.NameTaken), await TestHost.ErrorOf(await boss.TryApproveAsync(Broadcast, _hikers.Direct)));
        Assert.False(await host.MayBroadcastAsync(_hikers));
        Assert.False(await IsApproved(host, History, _hikers.Broadcast));
    }

    /// <summary>A store that is down touches neither Broadcast nor notifications (docs/approvals-contract.md §8).</summary>
    [Fact]
    public async Task HistoryThatIsNotReady_HoldsUpNoOtherService_AndGrowsWithTheChannel()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await boss.AskAsync(History, [_hikers.DirectProof(Admin)]);
        await boss.AskAsync(History, [_ridge.DirectProof(Admin)]);

        host.Rule.Refuse = (what, _) => what == History ? ServicesErrors.NotReady : null; // the store goes down
        Assert.Equal(ApprovalStates.Pending, (await ann.AskBroadcastAsync(_hikers)).State);
        await boss.ApproveAsync(Broadcast, _hikers.Direct);
        Assert.True(await host.MayBroadcastAsync(_hikers));
        Assert.True(await IsApproved(host, History, _hikers.Broadcast)); // part of the approved channel
        Assert.Contains(host.Rule.Checked, c => c.What == History && c.Sides.Contains(_hikers.Broadcast)); // it was asked

        // History itself is refused as before, also a second side that is asked for as such.
        Assert.Equal((503, ServicesErrors.NotReady), await TestHost.ErrorOf(await ann.TryAskAsync(History, _ridge.BothSides(ann.Identity))));
        host.Rule.Refuse = (_, _) => null;
        await ann.AskAsync(History, _ridge.BothSides(ann.Identity));
        host.Rule.Refuse = (what, _) => what == History ? ServicesErrors.NotReady : null;
        Assert.Equal((503, ServicesErrors.NotReady), await TestHost.ErrorOf(await boss.TryApproveAsync(History, _ridge.Direct)));
        Assert.False(await IsApproved(host, History, _ridge.Broadcast));
    }

    [Fact]
    public async Task ASecondBroadcastSide_IsRefused_AndToldTheFirst()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var me = ann.Identity;
        var boss = await host.AsAsync(Admin);
        await boss.AskAsync(Notifications, _hikers.BothSides(Admin)); // whichever service it was
        ConversationProof[] second = [_hikers.DirectProof(me), _ridge.BroadcastProof(me)];

        Assert.Equal((409, ServicesErrors.SideTaken, _hikers.Broadcast), await TestHost.RefusalOf(await ann.TryAskAsync(Broadcast, second, 1)));
        Assert.Equal((409, ServicesErrors.SideTaken, _hikers.Broadcast), await TestHost.RefusalOf(await ann.TryAskAsync(Notifications, second)));
        Assert.Equal((409, ServicesErrors.SideTaken, _hikers.Broadcast),
            await TestHost.RefusalOf(await boss.TryAskAsync(Broadcast, [_hikers.DirectProof(Admin), _ridge.BroadcastProof(Admin)], 1))); // an admin's too

        // A Broadcast side has one Direct side as well.
        Assert.Equal((409, ServicesErrors.SideTaken, _hikers.Broadcast),
            await TestHost.RefusalOf(await ann.TryAskAsync(Broadcast, [_ridge.DirectProof(me), _hikers.BroadcastProof(me)], 1)));
        Assert.Empty((await boss.OverviewAsync()).Requests);
        Assert.False(await host.MayBroadcastAsync(_ridge));
    }

    [Fact]
    public async Task AMereRequest_TiesNoSides_AndNeitherDoesANo()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var eve = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        var open = new TestChannel("Open", []); // anybody can name its Broadcast side

        // Eve pairs it with a channel of her own. Ann, who has the real Direct side, asks all the same.
        await eve.AskAsync(Broadcast, [_ridge.DirectProof(eve.Identity), open.BroadcastProof(eve.Identity)], 1);
        Assert.Equal(new ApprovalStatus(open.Direct, ApprovalStates.Pending, ByMe: true), await ann.AskBroadcastAsync(open, 2));
        Assert.Equal(2, (await boss.OverviewAsync()).Requests.Length);

        // The side both name does not say which request is meant.
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await boss.TryApproveAsync(Broadcast, open.Broadcast)));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await boss.TryDenyAsync(Broadcast, open.Broadcast)));
        Assert.Equal(HttpStatusCode.OK, (await eve.WithdrawAsync(Broadcast, open.Broadcast)).StatusCode); // she has only one
        await eve.AskAsync(Broadcast, [_ridge.DirectProof(eve.Identity), open.BroadcastProof(eve.Identity)], 1);

        await boss.DenyAsync(Broadcast, _ridge.Direct);
        Assert.False(await host.MayBroadcastAsync(open));
        await boss.ApproveAsync(Broadcast, open.Direct);
        Assert.True(await host.MayBroadcastAsync(open));
        Assert.Equal([ApprovalStates.Approved, ApprovalStates.Approved], (await ann.StatusAsync(Broadcast, open.BothSides(ann.Identity))).Select(s => s.State));
        Assert.Equal(ApprovalStates.Denied, await eve.StateAsync(Broadcast, _ridge.DirectProof(eve.Identity))); // the no to hers stays
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await boss.TryApproveAsync(Broadcast, _ridge.Direct))); // it has no Broadcast side now
        Assert.Equal((409, ServicesErrors.SideTaken, open.Broadcast),
            await TestHost.RefusalOf(await eve.TryAskAsync(Broadcast, [_ridge.DirectProof(eve.Identity), open.BroadcastProof(eve.Identity)], 1)));
    }

    [Fact]
    public async Task ANoToAnAddedSide_LeavesTheApprovalThereIs()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await boss.AskAsync(History, [_hikers.DirectProof(Admin)]);

        // Asking for a side that is not approved yet is a request, and changes nothing before the yes.
        Assert.Equal(ApprovalStates.Approved, (await ann.AskAsync(History, _hikers.BothSides(ann.Identity))).State);
        Assert.Equal([new(_hikers.Direct, ApprovalStates.Approved), new ApprovalStatus(_hikers.Broadcast, ApprovalStates.Pending, ByMe: true)],
            await ann.StatusAsync(History, _hikers.BothSides(ann.Identity)));
        Assert.False(await IsApproved(host, History, _hikers.Broadcast));

        await boss.DenyAsync(History, _hikers.Direct);
        Assert.True(await IsApproved(host, History, _hikers.Direct));
        Assert.Empty(host.Rule.Gone);
        Assert.Equal([ApprovalStates.Approved, ApprovalStates.Denied], (await ann.StatusAsync(History, _hikers.BothSides(ann.Identity))).Select(s => s.State));

        await ann.AskAsync(History, _hikers.BothSides(ann.Identity));
        await boss.ApproveAsync(History, _hikers.Direct);
        Assert.True(await IsApproved(host, History, _hikers.Broadcast));
        Assert.Equal([_hikers.Direct, _hikers.Broadcast], Assert.Single((await boss.OverviewAsync()).Decisions).Conversations);
    }

    [Fact]
    public async Task OnceTheyAreOneChannel_EitherSideStandsForBoth()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await boss.AskBroadcastAsync(_hikers);

        await ann.AskAsync(Notifications, [_hikers.DirectProof(ann.Identity)]);
        Assert.Equal(ApprovalStates.Pending, await ann.StateAsync(Notifications, _hikers.BroadcastProof(ann.Identity)));
        Assert.Equal([_hikers.Direct, _hikers.Broadcast], Assert.Single((await boss.OverviewAsync()).Requests).Conversations);
        await ann.AskAsync(Notifications, [_hikers.BroadcastProof(ann.Identity)]); // the same request
        Assert.Single((await boss.OverviewAsync()).Requests);

        await boss.ApproveAsync(Notifications, _hikers.Broadcast);
        Assert.True(await IsApproved(host, Notifications, _hikers.Direct) && await IsApproved(host, Notifications, _hikers.Broadcast));
    }

    [Fact]
    public async Task ANoAboutOneService_IsNotLiftedByAYesToAnother()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await ann.AskAsync(History, [_hikers.DirectProof(ann.Identity)]);
        await boss.DenyAsync(History, _hikers.Direct);
        await boss.AskAsync(History, [_hikers.BroadcastProof(Admin)]); // the server does not know yet that this is the same channel

        await boss.AskBroadcastAsync(_hikers);
        Assert.False(await IsApproved(host, History, _hikers.Direct));
        Assert.True(await IsApproved(host, History, _hikers.Broadcast));
        Assert.Empty(host.Rule.Gone);

        await boss.ApproveAsync(History, _hikers.Direct); // an answer about history is one for the channel
        Assert.True(await IsApproved(host, History, _hikers.Direct) && await IsApproved(host, History, _hikers.Broadcast));
        Assert.Single((await boss.OverviewAsync()).Decisions, d => d.What == History);
    }

    [Fact]
    public async Task TwoApprovals_OfOneChannelsSides_BecomeOne()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var boss = await host.AsAsync(Admin);
        await boss.AskAsync(History, [_hikers.DirectProof(Admin)]);
        await boss.AskAsync(History, [_hikers.BroadcastProof(Admin)]);
        Assert.Equal(2, (await boss.OverviewAsync()).Decisions.Length);

        await boss.AskAsync(History, _hikers.BothSides(Admin));
        Assert.Equal([_hikers.Direct, _hikers.Broadcast], Assert.Single((await boss.OverviewAsync()).Decisions).Conversations);
        await boss.TakeBackAsync(History, _hikers.Direct);
        Assert.False(await IsApproved(host, History, _hikers.Broadcast));
    }

    [Fact]
    public async Task ANoToARequest_ThatOnlyJoinsTwoApprovedSides_LeavesBothApproved()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await boss.AskAsync(History, [_hikers.DirectProof(Admin)]);
        await boss.AskAsync(History, [_hikers.BroadcastProof(Admin)]);
        await ann.AskAsync(History, _hikers.BothSides(ann.Identity));
        await boss.DenyAsync(History, _hikers.Direct);
        var overview = await boss.OverviewAsync();
        Assert.Empty(overview.Requests);
        Assert.All(overview.Decisions, d => Assert.True(d.Approved));
    }

    [Fact]
    public async Task WhenEverythingIsTakenBack_TheSidesAreFreeAgain()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var boss = await host.AsAsync(Admin);
        ConversationProof[] mistaken = [_hikers.DirectProof(Admin), _ridge.BroadcastProof(Admin)];
        await boss.AskAsync(Broadcast, mistaken, 1);
        await boss.AskAsync(History, mistaken);
        await boss.TakeBackAsync(Broadcast, _hikers.Direct);
        Assert.Equal((409, ServicesErrors.SideTaken, _ridge.Broadcast), await TestHost.RefusalOf(await boss.TryAskAsync(Broadcast, _hikers.BothSides(Admin), 1))); // history still holds them

        await boss.TakeBackAsync(History, _hikers.Direct);
        await boss.AskBroadcastAsync(_hikers);
        Assert.True(await host.MayBroadcastAsync(_hikers));
        Assert.False(await host.MayBroadcastAsync(_ridge));
        Assert.Equal(ApprovalStates.Denied, await boss.StateAsync(Broadcast, _ridge.BroadcastProof(Admin))); // the no stays for the side it is about
    }

    private static Task<bool> IsApproved(TestHost host, string what, string conversation)
        => host.Approvals.IsApprovedAsync(what, KeyedConversationId.TryParse(conversation, out var id) ? id : throw new ArgumentException(conversation));
}
