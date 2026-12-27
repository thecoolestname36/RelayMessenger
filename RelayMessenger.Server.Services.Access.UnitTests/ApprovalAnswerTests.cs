using System.Net;
using Microsoft.Extensions.DependencyInjection;
using RelayMessenger.Server.Services.Access.Services;
using RelayMessenger.Shared.Services;
using static RelayMessenger.Shared.Services.ApprovalKinds;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>What an admin does (docs/approvals-contract.md §4): approve, deny, take back, approve a channel in advance. And what a module may refuse.</summary>
public class ApprovalAnswerTests
{
    private static readonly TestChannel Hikers = new("Hikers");
    private static readonly TestIdentity Admin = new();

    [Fact]
    public async Task ApproveDenyAndTakeBack_EachForOneServiceOnly()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await ann.AskBroadcastAsync(Hikers, 3);
        await ann.AskAsync(Notifications, Hikers.BothSides(ann.Identity));

        var overview = await boss.ApproveAsync(Broadcast, Hikers.Direct);
        Assert.Equal(Notifications, Assert.Single(overview.Requests).What); // an approval for one thing is none for another
        var yes = Assert.Single(overview.Decisions);
        Assert.Equal((Broadcast, true, "!" + Admin.Node.ToString("x8"), 3), (yes.What, yes.Approved, yes.By, yes.Number));
        Assert.Equal([Hikers.Direct, Hikers.Broadcast], yes.Conversations);
        Assert.InRange(yes.AtMs, DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds(), DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());
        Assert.True(await IsApproved(host, Broadcast, Hikers.Direct));
        Assert.False(await IsApproved(host, Notifications, Hikers.Direct));
        Assert.False(await IsApproved(host, History, Hikers.Direct));

        await boss.DenyAsync(Notifications, Hikers.Broadcast); // any id of the channel names it
        Assert.Equal(ApprovalStates.Denied, await ann.StateAsync(Notifications, Hikers.DirectProof(ann.Identity)));
        Assert.Equal(ApprovalStates.Approved, await ann.StateAsync(Broadcast, Hikers.DirectProof(ann.Identity)));

        overview = await boss.TakeBackAsync(Broadcast, Hikers.Broadcast);
        Assert.All(overview.Decisions, d => Assert.False(d.Approved));
        Assert.False(await IsApproved(host, Broadcast, Hikers.Direct));
        Assert.False(await IsApproved(host, Broadcast, Hikers.Broadcast));
        var after = await ann.StatusAsync(Broadcast, Hikers.BothSides(ann.Identity));
        Assert.All(after, s => Assert.Equal((ApprovalStates.Denied, null), (s.State, s.Number))); // no number without the approval
    }

    [Fact]
    public async Task ANo_BlocksWhileItIsAskedForAgain_UntilAnAdminChangesIt()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var bob = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await ann.AskBroadcastAsync(Hikers);
        await boss.DenyAsync(Broadcast, Hikers.Direct);
        Assert.False(await host.MayBroadcastAsync(Hikers));

        Assert.Equal(ApprovalStates.Pending, (await bob.AskBroadcastAsync(Hikers, 5)).State); // anybody in it may ask again
        Assert.Equal(ApprovalStates.Pending, await ann.StateAsync(Broadcast, Hikers.DirectProof(ann.Identity)));
        Assert.False(await host.MayBroadcastAsync(Hikers));
        Assert.False(await IsApproved(host, Broadcast, Hikers.Direct));

        await boss.ApproveAsync(Broadcast, Hikers.Direct);
        Assert.True(await host.MayBroadcastAsync(Hikers));
        var only = Assert.Single((await boss.OverviewAsync()).Decisions); // the yes is in the no's place
        Assert.Equal((true, 5), (only.Approved, only.Number));
    }

    [Fact]
    public async Task AnAdmin_TurnsAnEarlierNoIntoAYes_WithTheNumberItWasAskedWith()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await ann.AskBroadcastAsync(Hikers, 6);
        await boss.DenyAsync(Broadcast, Hikers.Direct);
        Assert.Equal(6, Assert.Single((await boss.OverviewAsync()).Decisions).Number);

        await boss.ApproveAsync(Broadcast, Hikers.Broadcast);
        Assert.Equal([ApprovalStates.Approved, ApprovalStates.Approved], (await ann.StatusAsync(Broadcast, Hikers.BothSides(ann.Identity))).Select(s => s.State));
        Assert.Equal(6, (await ann.StatusAsync(Broadcast, Hikers.DirectProof(ann.Identity)))[0].Number);

        await boss.TakeBackAsync(Broadcast, Hikers.Direct); // and one that was taken back
        await boss.ApproveAsync(Broadcast, Hikers.Direct);
        Assert.True(await host.MayBroadcastAsync(Hikers));
    }

    [Fact]
    public async Task NothingIsApproved_ThatNobodyHasAskedFor()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var boss = await host.AsAsync(Admin);
        var (ann, bob) = (new TestIdentity(), new TestIdentity());
        var message = KeyedConversationId.Direct(ann.PublicKey, bob.PublicKey).ToString();
        foreach (var what in All)
        {
            foreach (var id in new[] { message, Hikers.Direct, Hikers.Broadcast, "junk" })
            {
                Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await boss.TryApproveAsync(what, id)));
                Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await boss.TryDenyAsync(what, id)));
                Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await boss.TryTakeBackAsync(what, id)));
            }
            // A message between two others: an admin is not in it, so an admin cannot ask for it either.
            Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await boss.TryAskAsync(what, [new(message)])));
        }
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await boss.TryApproveAsync("mail", Hikers.Direct)));
        Assert.False(File.Exists(host.StateFile));

        // One of the two asks: now it can be.
        var asker = await host.AsAsync(ann);
        await asker.AskAsync(Broadcast, [new(message)]);
        await boss.ApproveAsync(Broadcast, message);
        Assert.True(await IsApproved(host, Broadcast, message));
    }

    [Fact]
    public async Task AnAdminsOwnRequest_IsApprovedAtOnce_WithTheCertificateOfAChannelTheyAreIn()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var boss = await host.AsAsync(Admin);
        Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await boss.TryAskAsync(Broadcast, [new(Hikers.Direct), new(Hikers.Broadcast)], 2)));
        Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await boss.TryAskAsync(Broadcast, Hikers.BothSides(new TestIdentity()), 2)));
        Assert.False(await host.MayBroadcastAsync(Hikers));

        Assert.Equal(new ApprovalStatus(Hikers.Direct, ApprovalStates.Approved, 2), await boss.AskBroadcastAsync(Hikers, 2));
        Assert.True(await host.MayBroadcastAsync(Hikers));
        var overview = await boss.OverviewAsync();
        Assert.Empty(overview.Requests);
        Assert.Equal("!" + Admin.Node.ToString("x8"), Assert.Single(overview.Decisions).By);

        // An admin who is one of the two needs nobody else's answer.
        var peer = new TestIdentity();
        Assert.Equal(ApprovalStates.Approved, (await boss.AskAsync(Broadcast, [boss.With(peer)])).State);
        Assert.True(await host.MayBroadcastAsync(peer, Admin.Node));
    }

    [Fact]
    public async Task AnAdminsOwnRequest_AnswersTheOneThatIsOpen_WithTheAdminsNumber()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await ann.AskBroadcastAsync(Hikers, 3);
        await boss.AskBroadcastAsync(Hikers, 5);
        Assert.Empty((await boss.OverviewAsync()).Requests);
        Assert.Equal(5, (await ann.StatusAsync(Broadcast, Hikers.DirectProof(ann.Identity)))[0].Number);
        Assert.Contains((new ApprovalNews(Broadcast, Hikers.Direct, ApprovalStates.Approved, 5), ann.Identity.Key), host.Notifier.ApprovalChanged);
    }

    [Fact]
    public async Task AChannelWithNoKey_IsApprovedAsAnyOther_ItsBroadcastSideByItsName()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var open = new TestChannel("Open", []);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        Assert.Null(open.BroadcastProof(ann.Identity).Proof);

        // Any proven user may ask, for all three. An admin approves it in advance by naming it.
        Assert.Equal(ApprovalStates.Pending, (await ann.AskAsync(History, open.BothSides(ann.Identity))).State);
        Assert.Equal(ApprovalStates.Pending, (await ann.AskAsync(Notifications, open.BothSides(ann.Identity))).State);
        Assert.Equal(ApprovalStates.Approved, (await boss.AskAsync(Broadcast, open.BothSides(Admin), 4)).State);
        Assert.True(await host.MayBroadcastAsync(open));

        await boss.ApproveAsync(History, open.Broadcast);
        await boss.ApproveAsync(Notifications, open.Broadcast);
        foreach (var what in All) Assert.True(await IsApproved(host, what, open.Broadcast));
        Assert.True(await IsApproved(host, History, open.Direct));

        // Its Direct side has a certificate, which it needs.
        Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await ann.TryAskAsync(Broadcast, [new(open.Direct), new(open.Broadcast)], 4)));
    }

    [Fact]
    public async Task TwoChannels_MayHaveTheSameNumber()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var boss = await host.AsAsync(Admin);
        var ridge = new TestChannel("Ridge");
        await boss.AskBroadcastAsync(Hikers, 1);
        await boss.AskBroadcastAsync(ridge, 1);
        Assert.Equal([1, 1], (await boss.StatusAsync(Broadcast, Hikers.DirectProof(Admin), ridge.BroadcastProof(Admin))).Select(s => s.Number!.Value));
        Assert.True(await host.MayBroadcastAsync(Hikers) && await host.MayBroadcastAsync(ridge));
    }

    [Fact]
    public async Task ApprovalsAndDenials_SurviveARestart_AndRequestsDoNot()
    {
        var dir = Directory.CreateTempSubdirectory("access-restart-").FullName;
        try
        {
            var (ann, bob) = (new TestIdentity(), new TestIdentity());
            var ridge = new TestChannel("Ridge");
            await using (var host = await TestHost.StartAsync([Admin], dir: dir))
            {
                var app = await host.AsAsync(ann);
                var boss = await host.AsAsync(Admin);
                await app.AskBroadcastAsync(Hikers, 3);
                await boss.ApproveAsync(Broadcast, Hikers.Direct);
                await app.AskBroadcastAsync(ridge, 4);
                await boss.DenyAsync(Broadcast, ridge.Direct);
                await app.AskAsync(Broadcast, [app.With(bob)]);
                await boss.ApproveAsync(Broadcast, app.With(bob).Id);
                await app.AskAsync(History, [app.With(bob)]);
            }

            await using var again = await TestHost.StartAsync([Admin], dir: dir);
            var after = await again.AsAsync(ann);
            Assert.True(await again.MayBroadcastAsync(Hikers));
            Assert.True(await again.MayBroadcastAsync(bob, ann.Node));
            Assert.Equal(new ApprovalStatus(Hikers.Broadcast, ApprovalStates.Approved, 3), (await after.StatusAsync(Broadcast, Hikers.BroadcastProof(ann)))[0]);
            Assert.False(await again.MayBroadcastAsync(ridge));
            Assert.Equal(ApprovalStates.Denied, await after.StateAsync(Broadcast, ridge.DirectProof(ann)));
            Assert.Equal(ApprovalStates.None, await after.StateAsync(History, after.With(bob)));
            Assert.Equal(["approvals.json", "relay.key"], Directory.GetFiles(dir).Select(Path.GetFileName).Order()); // the one file of Access
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task AModulesRule_RefusesWhenAsked_SoThatNobodyWaitsForAYesThatCannotCome()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        host.Rule.Refuse = (what, _) => what == History ? ServicesErrors.NotReady : null;
        Assert.Equal((503, ServicesErrors.NotReady), await TestHost.ErrorOf(await ann.TryAskAsync(History, Hikers.BothSides(ann.Identity))));
        Assert.Equal((503, ServicesErrors.NotReady), await TestHost.ErrorOf(await boss.TryAskAsync(History, Hikers.BothSides(Admin))));
        Assert.Equal(ApprovalStates.None, await ann.StateAsync(History, Hikers.DirectProof(ann.Identity)));
        await ann.AskAsync(Notifications, Hikers.BothSides(ann.Identity)); // the others are not touched
    }

    [Fact]
    public async Task AModulesRule_IsAskedAgainBeforeTheYes_AndTheRequestStaysOpen()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        var ridge = new TestChannel("Ridge");
        await boss.AskAsync(History, [ridge.DirectProof(Admin)]);
        await ann.AskAsync(History, Hikers.BothSides(ann.Identity));

        host.Rule.Refuse = (_, _) => ServicesErrors.NameTaken; // meanwhile another key has the name
        Assert.Equal((409, ServicesErrors.NameTaken), await TestHost.ErrorOf(await boss.TryApproveAsync(History, Hikers.Direct)));
        Assert.False(await IsApproved(host, History, Hikers.Direct));
        Assert.Single((await boss.OverviewAsync()).Requests);
        var (what, sides, approved) = host.Rule.Checked.Last();
        Assert.Equal(History, what);
        Assert.Equal([Hikers.Direct, Hikers.Broadcast], sides);
        Assert.Equal([ridge.Direct], approved); // what else is approved for it, so the rule need not ask back

        host.Rule.Refuse = (_, _) => null;
        await boss.ApproveAsync(History, Hikers.Direct);
        await boss.TakeBackAsync(History, Hikers.Direct);
        host.Rule.Refuse = (_, _) => ServicesErrors.NameTaken;
        Assert.Equal((409, ServicesErrors.NameTaken), await TestHost.ErrorOf(await boss.TryApproveAsync(History, Hikers.Direct))); // an earlier no as well
    }

    [Fact]
    public async Task TakingBack_TellsEveryModule_WithAllSides_AfterItIsSaved()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var boss = await host.AsAsync(Admin);
        var ridge = new TestChannel("Ridge");
        await boss.AskAsync(History, Hikers.BothSides(Admin));
        await boss.AskAsync(History, [ridge.DirectProof(Admin)]);
        var approvedThen = true;
        host.Rule.OnGone = _ => approvedThen = IsApproved(host, History, Hikers.Direct).GetAwaiter().GetResult();

        await boss.TakeBackAsync(History, Hikers.Broadcast); // the rule before this one fails (TestHost), which stops nothing

        var (what, sides, approved) = Assert.Single(host.Rule.Gone);
        Assert.Equal(History, what);
        Assert.Equal([Hikers.Direct, Hikers.Broadcast], sides);
        Assert.Equal([ridge.Direct], approved);
        Assert.False(approvedThen); // or a packet that comes in while it deletes would be stored
    }

    [Fact]
    public async Task ATakingBack_WhoseCallerGoesAway_IsStillFinished()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var boss = await host.AsAsync(Admin);
        await boss.AskAsync(History, Hikers.BothSides(Admin));
        host.Notifier.Clear();

        // The admin closes the tab as the module is told.
        using var aborted = new CancellationTokenSource();
        host.Rule.OnGone = ct => { aborted.Cancel(); ct.ThrowIfCancellationRequested(); };
        try { await host.Services.GetRequiredService<IApprovalService>().TakeBackAsync(Admin.Key, new ApprovalBody(History, Hikers.Direct), aborted.Token); }
        catch (OperationCanceledException) { } // nobody reads the answer

        Assert.False(await IsApproved(host, History, Hikers.Direct));
        Assert.Contains("\"approved\": false", File.ReadAllText(host.StateFile));
        Assert.Contains(host.Notifier.ApprovalChanged, n => n.News == new ApprovalNews(History, Hikers.Direct, ApprovalStates.Denied));
    }

    [Fact]
    public async Task AnAnswerThatCannotBeSaved_ChangesNothing_AndCanBeTriedAgain()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await boss.AskAsync(History, [boss.With(ann.Identity)]);
        await ann.AskBroadcastAsync(Hikers);
        host.Notifier.Clear();

        Directory.CreateDirectory(host.StateFile + ".tmp"); // the write fails, as on a full disk
        Assert.Equal(HttpStatusCode.InternalServerError, (await boss.TryApproveAsync(Broadcast, Hikers.Direct)).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, (await boss.TryTakeBackAsync(History, boss.With(ann.Identity).Id)).StatusCode);
        Assert.False(await host.MayBroadcastAsync(Hikers));
        Assert.Equal(ApprovalStates.Pending, await ann.StateAsync(Broadcast, Hikers.DirectProof(ann.Identity)));
        Assert.Equal(ApprovalStates.Approved, await ann.StateAsync(History, ann.With(Admin)));
        Assert.Empty(host.Rule.Gone);
        Assert.Empty(host.Notifier.ApprovalChanged);

        Directory.Delete(host.StateFile + ".tmp");
        await boss.ApproveAsync(Broadcast, Hikers.Direct);
        Assert.True(await host.MayBroadcastAsync(Hikers));
    }

    [Fact]
    public async Task ManyAnswersAtOnce_AreAllKept()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var boss = await host.AsAsync(Admin);
        var messages = Enumerable.Range(0, 40).Select(_ => boss.With(new TestIdentity())).ToArray();
        await Task.WhenAll(messages.Select(m => boss.AskAsync(Notifications, [m])));
        Assert.Equal(40, (await host.Approvals.GetApprovedAsync(Notifications)).Count);
        await Task.WhenAll(messages.Take(20).Select(m => boss.TakeBackAsync(Notifications, m.Id)));
        Assert.Equal(messages.Skip(20).Select(m => m.Id).Order(), (await host.Approvals.GetApprovedAsync(Notifications)).Select(id => id.ToString()).Order());
    }

    [Fact]
    public async Task WhatTheModulesAsk_GoesByTheWholeId_AndIsOneListUntilSomethingChanges()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        var twin = new TestChannel("Hikers"); // the same name on another key
        await boss.AskAsync(Notifications, Hikers.BothSides(Admin));
        await boss.AskAsync(Notifications, [boss.With(ann.Identity)]);
        await boss.AskAsync(History, [boss.With(new TestIdentity())]);
        Assert.False(await IsApproved(host, Notifications, twin.Broadcast));
        Assert.False(await IsApproved(host, Notifications, twin.Direct));

        var approved = await host.Approvals.GetApprovedAsync(Notifications);
        Assert.Equal([Hikers.Direct, Hikers.Broadcast, boss.With(ann.Identity).Id], approved.Select(id => id.ToString()));
        Assert.Same(approved, await host.Approvals.GetApprovedAsync(Notifications));
        Assert.Empty(await host.Approvals.GetApprovedAsync(Broadcast));

        async Task<IEnumerable<string>> SidesAsync(string what, string id) => (await host.Approvals.GetSidesAsync(what, KeyedConversationId.TryParse(id, out var parsed) ? parsed : throw new ArgumentException(id))).Select(s => s.ToString());
        Assert.Equal([Hikers.Direct, Hikers.Broadcast], await SidesAsync(Notifications, Hikers.Direct)); // the Direct side first, whichever was named
        Assert.Equal([Hikers.Direct, Hikers.Broadcast], await SidesAsync(Notifications, Hikers.Broadcast));
        Assert.Equal([boss.With(ann.Identity).Id], await SidesAsync(Notifications, boss.With(ann.Identity).Id));
        Assert.Empty(await SidesAsync(History, Hikers.Direct));
        Assert.Empty(await SidesAsync(Notifications, twin.Broadcast));

        Assert.Equal([boss.With(ann.Identity).Id], (await host.Approvals.GetApprovedMessagesAsync(Notifications, ann.Identity.PublicKey)).Select(id => id.ToString()));
        Assert.Empty(await host.Approvals.GetApprovedMessagesAsync(History, ann.Identity.PublicKey));
        Assert.Empty(await host.Approvals.GetApprovedMessagesAsync(Notifications, new TestIdentity().PublicKey));

        await boss.TakeBackAsync(Notifications, boss.With(ann.Identity).Id);
        Assert.Equal(2, (await host.Approvals.GetApprovedAsync(Notifications)).Count);
        Assert.Equal(3, approved.Count); // the list a caller holds is not changed under it
    }

    [Fact]
    public async Task OnlyAnAdmin_SeesTheInboxAndAnswers()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        await ann.AskBroadcastAsync(Hikers);
        Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await ann.GetAsync(ServicesRoutes.ApprovalsAdmin)));
        Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await ann.TryApproveAsync(Broadcast, Hikers.Direct)));
        Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await ann.TryDenyAsync(Broadcast, Hikers.Direct)));
        Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await ann.TryTakeBackAsync(Broadcast, Hikers.Direct)));
        Assert.Equal((401, ServicesErrors.NotProven), await TestHost.ErrorOf(await host.Client.GetAsync(ServicesRoutes.ApprovalsAdmin)));
        Assert.False(await host.MayBroadcastAsync(Hikers));
    }

    [Fact]
    public async Task WithoutAnAdmin_NobodyCouldAnswer_SoTheRoutesAreNotThere()
    {
        await using var host = await TestHost.StartAsync();
        var ann = await host.AsAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await ann.TryAskAsync(Broadcast, Hikers.BothSides(ann.Identity), 1)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ann.PostAsync(ServicesRoutes.ApprovalStatus, new ApprovalStatusRequest(Broadcast, []))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ann.GetAsync(ServicesRoutes.ApprovalsAdmin)).StatusCode);
        Assert.Equal(ServicesAccess.Anonymous, (await ann.MeAsync()).Access);
        Assert.False(await host.MayBroadcastAsync(Hikers)); // the relay still gets its answer
    }

    private static Task<bool> IsApproved(TestHost host, string what, string conversation)
        => host.Approvals.IsApprovedAsync(what, KeyedConversationId.TryParse(conversation, out var id) ? id : throw new ArgumentException(conversation));
}
