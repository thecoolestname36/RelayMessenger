using System.Net;
using RelayMessenger.Shared.Services;
using static RelayMessenger.Shared.Services.ApprovalKinds;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>
/// A channel has two ids, one for each side (docs/conversation-modes-plan.md §6), and one answer for each service, which holds for both. The
/// server learns that they are one channel when an approved request names both, or a member names the one of the approval's thumbprint.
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

        // History itself is refused as before, also a second side that is named for it.
        Assert.Equal((503, ServicesErrors.NotReady), await TestHost.ErrorOf(await ann.TryNameSidesAsync(History, _ridge.BothSides(ann.Identity))));
        Assert.Equal((503, ServicesErrors.NotReady), await TestHost.ErrorOf(await ann.TryAskAsync(History, [new TestChannel("Other").DirectProof(ann.Identity)])));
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

    /// <summary>
    /// History was approved while nothing of the channel had been on the air. A radio writes there, and a member's app names the side it writes on:
    /// the approval is the channel's, so nobody is asked, and it is still the one answer it was.
    /// </summary>
    [Fact]
    public async Task ASideThatAMemberNames_IsCoveredByTheYesThereIs_AndTakingItBackTakesItFromBoth()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, bob, boss) = (await host.AsAsync(), await host.AsAsync(), await host.AsAsync(Admin));
        await ann.AskAsync(History, [_hikers.DirectProof(ann.Identity)]);
        var given = Assert.Single((await boss.ApproveAsync(History, _hikers.Direct)).Decisions);
        host.Notifier.Clear();
        host.Rule.Checked.Clear();

        Assert.Equal(new ApprovalStatus(_hikers.Broadcast, ApprovalStates.Approved), await bob.NameSidesAsync(History, _hikers));
        var now = await boss.OverviewAsync();
        Assert.Empty(now.Requests);
        var covered = Assert.Single(now.Decisions);
        Assert.Equal([_hikers.Direct, _hikers.Broadcast], covered.Conversations);
        Assert.Equal((given.By, given.AtMs, true), (covered.By, covered.AtMs, covered.Approved));
        Assert.Contains((History, true), host.Rule.Checked.Select(c => (c.What, c.Sides.Contains(_hikers.Broadcast)))); // the module had its say
        Assert.Equal([new ApprovalNews(History, _hikers.Broadcast, ApprovalStates.Approved)], host.Notifier.ApprovalChanged.Select(n => n.News));
        await ann.NameSidesAsync(History, _hikers); // every member's app does it
        Assert.Single((await boss.OverviewAsync()).Decisions);

        var refused = Assert.Single((await boss.TakeBackAsync(History, _hikers.Direct)).Decisions);
        Assert.False(refused.Approved);
        Assert.Equal([_hikers.Direct, _hikers.Broadcast], refused.Conversations);
        Assert.False(await IsApproved(host, History, _hikers.Direct) || await IsApproved(host, History, _hikers.Broadcast));
        Assert.Equal([_hikers.Direct, _hikers.Broadcast], Assert.Single(host.Rule.Gone).Sides); // both are deleted
        Assert.Equal([ApprovalStates.Denied, ApprovalStates.Denied], (await bob.StatusAsync(History, _hikers.BothSides(bob.Identity))).Select(s => s.State));

        // And one answer brings both back.
        await boss.ApproveAsync(History, _hikers.Direct);
        Assert.True(await IsApproved(host, History, _hikers.Direct) && await IsApproved(host, History, _hikers.Broadcast));
    }

    /// <summary>
    /// Finding of 2026-12-28. Eve is in Hikers, whose approvals say its Direct side alone, and names a side she made up, or Ridge's, which she is in too.
    /// Both her certificates are good. The server believed her, and the channel's own side was then the one it refused.
    /// </summary>
    [Fact]
    public async Task AMembersWordAboutAnotherSide_IsRefused_AndTheChannelsOwnIsCoveredAfterwards()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, eve, boss) = (await host.AsAsync(), await host.AsAsync(), await host.AsAsync(Admin));
        foreach (var what in new[] { History, Notifications })
        {
            await ann.AskAsync(what, [_hikers.DirectProof(ann.Identity)]);
            await boss.ApproveAsync(what, _hikers.Direct);
        }
        var before = (await boss.OverviewAsync()).Decisions;
        foreach (var other in new[] { new TestChannel("Hikers"), _ridge })
        {
            ConversationProof[] wrong = [_hikers.DirectProof(eve.Identity), other.BroadcastProof(eve.Identity)];
            foreach (var what in new[] { History, Notifications }) Assert.Equal((409, ServicesErrors.SideTaken, null), await TestHost.RefusalOf(await eve.TryNameSidesAsync(what, wrong)));
            Assert.Equal((409, ServicesErrors.SideTaken, null), await TestHost.RefusalOf(await eve.TryAskAsync(History, wrong)));       // nor by asking for what is there
            Assert.Equal((409, ServicesErrors.SideTaken, null), await TestHost.RefusalOf(await eve.TryAskAsync(Broadcast, wrong, 1))); // or for something else
            Assert.False(await IsApproved(host, History, other.Broadcast));
        }
        var now = await boss.OverviewAsync();
        Assert.Empty(now.Requests);
        Assert.Equal(before.Select(d => (d.What, d.AtMs, d.Thumbprint, string.Join(' ', d.Conversations))), now.Decisions.Select(d => (d.What, d.AtMs, d.Thumbprint, string.Join(' ', d.Conversations))));

        Assert.Equal(ApprovalStates.Approved, (await ann.NameSidesAsync(History, _hikers)).State);
        Assert.True(await IsApproved(host, Notifications, _hikers.Broadcast)); // the channel is one for every service
        Assert.All((await boss.OverviewAsync()).Decisions, d => Assert.Null(d.Thumbprint)); // it has the side itself now
    }

    [Fact]
    public async Task ADirectSideAlone_ComesWithTheThumbprintOfTheOther_AndNothingElseDoes()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
        var me = ann.Identity;
        var bad = (400, ServicesErrors.BadRequest);
        Task<HttpResponseMessage> PostAsync(ConversationProof[] sides, string? thumbprint, Who? who = null) => (who ?? ann).PostAsync(ServicesRoutes.ApprovalRequests, new ApprovalRequestBody(History, sides, Thumbprint: thumbprint));
        foreach (var none in new[] { null, "", "hikers", _hikers.Thumbprint.ToUpperInvariant() })
        {
            Assert.Equal(400, (int)(await PostAsync([_hikers.DirectProof(me)], none)).StatusCode);
            Assert.Equal(400, (int)(await PostAsync([_hikers.DirectProof(Admin)], none, boss)).StatusCode);
        }
        Assert.Equal(bad, await TestHost.ErrorOf(await PostAsync(_hikers.BothSides(me), _hikers.Thumbprint)));
        Assert.Equal(bad, await TestHost.ErrorOf(await PostAsync([ann.With(boss.Identity)], _hikers.Thumbprint)));

        await ann.AskAsync(History, [_hikers.DirectProof(me)]);
        Assert.Equal(_hikers.Thumbprint, Assert.Single((await boss.OverviewAsync()).Requests).Thumbprint); // for an admin's app that has the channel
        Assert.Equal(_hikers.Thumbprint, Assert.Single((await boss.ApproveAsync(History, _hikers.Direct)).Decisions).Thumbprint);
        Assert.Equal(_hikers.Thumbprint, Assert.Single((await boss.TakeBackAsync(History, _hikers.Direct)).Decisions).Thumbprint);
        Assert.Equal(_hikers.Thumbprint, Assert.Single((await boss.ApproveAsync(History, _hikers.Direct)).Decisions).Thumbprint); // an earlier no, changed
    }

    [Fact]
    public async Task ARequestThatWaits_WithAnotherThumbprint_IsNotApprovedOnceTheChannelIsKnown()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, eve, boss) = (await host.AsAsync(), await host.AsAsync(), await host.AsAsync(Admin));
        await eve.AskAsync(Notifications, [_hikers.DirectProof(eve.Identity)], thumbprint: _ridge.Thumbprint); // nothing says otherwise yet
        await ann.AskAsync(History, [_hikers.DirectProof(ann.Identity)]);
        await boss.ApproveAsync(History, _hikers.Direct);
        Assert.Equal((409, ServicesErrors.SideTaken), await TestHost.ErrorOf(await boss.TryApproveAsync(Notifications, _hikers.Direct)));
        Assert.False(await IsApproved(host, Notifications, _hikers.Direct));
        await boss.DenyAsync(Notifications, _hikers.Direct); // which is how the admin is rid of it
        Assert.True(await IsApproved(host, History, _hikers.Direct));
    }

    /// <summary>What is left: whoever asks first can send a wrong thumbprint, and an admin who is not in the channel cannot know. One who is puts it right.</summary>
    [Fact]
    public async Task AWrongThumbprintThatWasApproved_IsPutRightByAnAdminInTheChannel_OrByTakingEverythingBack()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, eve, boss) = (await host.AsAsync(), await host.AsAsync(), await host.AsAsync(Admin));
        await eve.AskAsync(History, [_hikers.DirectProof(eve.Identity)], thumbprint: _ridge.Thumbprint);
        await boss.ApproveAsync(History, _hikers.Direct);
        Assert.Equal((409, ServicesErrors.SideTaken), await TestHost.ErrorOf(await ann.TryNameSidesAsync(History, _hikers.BothSides(ann.Identity))));

        await boss.AskAsync(History, [_hikers.DirectProof(Admin)]); // the admin's app has the channel
        Assert.Equal(ApprovalStates.Approved, (await ann.NameSidesAsync(History, _hikers)).State);

        await boss.TakeBackAsync(History, _hikers.Direct);
        await boss.ForgetAsync(History, _hikers.Direct);
        await eve.AskAsync(History, [_hikers.DirectProof(eve.Identity)], thumbprint: _ridge.Thumbprint);
        await boss.ApproveAsync(History, _hikers.Direct);
        await boss.TakeBackAsync(History, _hikers.Direct);
        await ann.AskAsync(History, [_hikers.DirectProof(ann.Identity)]);
        await boss.ApproveAsync(History, _hikers.Direct);
        Assert.Equal(ApprovalStates.Approved, (await ann.NameSidesAsync(History, _hikers)).State);
    }

    /// <summary>An answer from before 2026-12-28 has no thumbprint: a member's word is not enough then, an admin's is.</summary>
    [Fact]
    public async Task AnAnswerWithoutAThumbprint_TakesASideFromAnAdminOnly()
    {
        var dir = Directory.CreateTempSubdirectory("access-old-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "approvals.json"), $$"""{ "decisions": [ { "what": "history", "conversations": ["{{_hikers.Direct}}"], "approved": true, "by": "!0a0b0c0d", "at": 5 } ] }""");
            await using var host = await TestHost.StartAsync([Admin], dir: dir);
            var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
            Assert.Equal((409, ServicesErrors.SideTaken), await TestHost.ErrorOf(await ann.TryNameSidesAsync(History, _hikers.BothSides(ann.Identity))));
            Assert.Equal(ApprovalStates.Approved, (await boss.NameSidesAsync(History, _hikers)).State);
            Assert.True(await IsApproved(host, History, _hikers.Broadcast));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task NamingTheSides_OfAChannelWithoutAYes_AsksForNothingAndChangesNothing()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
        Assert.Equal(ApprovalStates.None, (await ann.NameSidesAsync(History, _hikers)).State);
        Assert.Empty((await boss.OverviewAsync()).Requests);

        await ann.AskAsync(History, [_hikers.DirectProof(ann.Identity)]);
        await ann.NameSidesAsync(History, _hikers);
        Assert.Equal([_hikers.Direct], Assert.Single((await boss.OverviewAsync()).Requests).Conversations);

        await boss.ApproveAsync(History, _hikers.Direct);
        await boss.TakeBackAsync(History, _hikers.Direct); // a moment before the member's app names them
        await ann.NameSidesAsync(History, _hikers);
        var now = await boss.OverviewAsync();
        Assert.Empty(now.Requests);
        Assert.False(Assert.Single(now.Decisions).Approved);
    }

    [Fact]
    public async Task OnlyAMemberOfBoth_NamesTheSides_OfOneChannel()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
        var me = ann.Identity;
        await boss.AskAsync(History, [_hikers.DirectProof(Admin)]);

        Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await ann.TryNameSidesAsync(History, _hikers.DirectProof(me), new ConversationProof(_hikers.Broadcast))));
        Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await ann.TryNameSidesAsync(History, new ConversationProof(_hikers.Direct), _hikers.BroadcastProof(me))));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await ann.TryNameSidesAsync("everything", _hikers.BothSides(me))));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await ann.TryNameSidesAsync(History, _hikers.DirectProof(me), _ridge.DirectProof(me))));
        Assert.Equal(HttpStatusCode.BadRequest, (await ann.TryNameSidesAsync(History, _hikers.DirectProof(me))).StatusCode);
        Assert.False(await IsApproved(host, History, _hikers.Broadcast));

        await boss.AskBroadcastAsync(_ridge); // the Broadcast side of another channel
        Assert.Equal((409, ServicesErrors.SideTaken), await TestHost.ErrorOf(await ann.TryNameSidesAsync(History, _hikers.DirectProof(me), _ridge.BroadcastProof(me))));
    }

    /// <summary>
    /// Everybody can prove a channel on a public key, or on none, so the word of a member of some approved channel is not enough: it would have
    /// all that radios write in LongFast stored.
    /// </summary>
    [Fact]
    public async Task ASideThatAnybodyCanProve_IsAddedByAnAdminOnly()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
        foreach (var open in new[] { new TestChannel("LongFast", Convert.FromHexString("d4f1bb3a20290759f0bcffabcf4e6901")), new TestChannel("Open", []) })
        {
            await boss.AskAsync(History, [open.DirectProof(Admin)]);
            await ann.NameSidesAsync(History, open);
            await ann.AskAsync(History, open.BothSides(ann.Identity)); // nor by asking for both
            Assert.False(await IsApproved(host, History, open.Broadcast));
            Assert.Empty((await boss.OverviewAsync()).Requests);

            await boss.NameSidesAsync(History, open);
            Assert.True(await IsApproved(host, History, open.Broadcast));
        }
    }

    /// <summary>Ann's app has heard a radio in the channel and the admin's has not: the admin's yes is the channel's, and Ann's request is answered by it.</summary>
    [Fact]
    public async Task AYesByTheDirectSideAlone_AnswersARequestThatNamedBoth()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
        await ann.AskAsync(History, _hikers.BothSides(ann.Identity));
        await boss.AskAsync(History, [_hikers.DirectProof(Admin)]);
        var now = await boss.OverviewAsync();
        Assert.Empty(now.Requests); // so nothing is left to deny in part
        Assert.True(Assert.Single(now.Decisions).Approved);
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
        await ann.AskAsync(Notifications, _hikers.BothSides(ann.Identity)); // the same request
        Assert.Single((await boss.OverviewAsync()).Requests);

        await boss.ApproveAsync(Notifications, _hikers.Broadcast);
        Assert.True(await IsApproved(host, Notifications, _hikers.Direct) && await IsApproved(host, Notifications, _hikers.Broadcast));
    }

    [Fact]
    public async Task ANoAboutOneService_IsNotLiftedByAYesToAnother_AndIsTheWholeChannelsFromThenOn()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
        await ann.AskAsync(History, [_hikers.DirectProof(ann.Identity)]);
        await boss.DenyAsync(History, _hikers.Direct);

        await boss.AskBroadcastAsync(_hikers);
        Assert.False(await IsApproved(host, History, _hikers.Direct) || await IsApproved(host, History, _hikers.Broadcast));
        Assert.Equal([ApprovalStates.Denied, ApprovalStates.Denied], (await ann.StatusAsync(History, _hikers.BothSides(ann.Identity))).Select(s => s.State));

        // "Remove" takes it off the list at the first tap, and both sides are told.
        host.Notifier.Clear();
        await boss.ForgetAsync(History, _hikers.Direct);
        Assert.Equal([new ApprovalNews(History, _hikers.Direct, ApprovalStates.None), new ApprovalNews(History, _hikers.Broadcast, ApprovalStates.None)],
            host.Notifier.ApprovalChanged.Select(n => n.News));
        Assert.DoesNotContain((await boss.OverviewAsync()).Decisions, d => d.What == History);

        await ann.AskAsync(History, [_hikers.DirectProof(ann.Identity)]);
        await boss.ApproveAsync(History, _hikers.Direct); // an answer about history is one for the channel
        Assert.True(await IsApproved(host, History, _hikers.Direct) && await IsApproved(host, History, _hikers.Broadcast));
        Assert.Single((await boss.OverviewAsync()).Decisions, d => d.What == History);
    }

    /// <summary>What radios write is part of a channel, and not one by itself: no answer can be about it alone.</summary>
    [Fact]
    public async Task ABroadcastSideAlone_IsNotAskedFor()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
        await boss.AskAsync(Notifications, _hikers.BothSides(Admin));
        foreach (var what in new[] { History, Notifications })
        {
            Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await ann.TryAskAsync(what, [_hikers.BroadcastProof(ann.Identity)])));
            Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await boss.TryAskAsync(what, [_hikers.BroadcastProof(Admin)])));
        }
    }

    /// <summary>A no to a request that pairs a side of somebody else's channel with one's own leaves that channel's answers as they are.</summary>
    [Fact]
    public async Task ANoToARequestWithAnotherChannelsSide_IsAboutTheAskersOwn()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (eve, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
        await eve.AskAsync(History, [_ridge.DirectProof(eve.Identity), _hikers.BroadcastProof(eve.Identity)]);
        await boss.AskAsync(History, _hikers.BothSides(Admin));

        await boss.DenyAsync(History, _ridge.Direct);

        Assert.True(await IsApproved(host, History, _hikers.Broadcast));
        Assert.Empty(host.Rule.Gone);
        var now = await boss.OverviewAsync();
        Assert.Equal([_ridge.Direct], Assert.Single(now.Decisions, d => !d.Approved).Conversations);
        Assert.Equal([_hikers.Direct, _hikers.Broadcast], Assert.Single(now.Decisions, d => d.Approved).Conversations);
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
        Assert.Equal(ApprovalStates.None, await boss.StateAsync(Broadcast, _ridge.BroadcastProof(Admin))); // the no was the mistaken channel's, and went with it
    }

    private static Task<bool> IsApproved(TestHost host, string what, string conversation)
        => host.Approvals.IsApprovedAsync(what, KeyedConversationId.TryParse(conversation, out var id) ? id : throw new ArgumentException(conversation));
}
