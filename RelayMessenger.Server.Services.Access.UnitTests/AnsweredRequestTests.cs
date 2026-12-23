using System.Net;
using Microsoft.Extensions.DependencyInjection;
using RelayMessenger.Shared.Services;
using static RelayMessenger.Shared.Services.ApprovalKinds;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>
/// An admin answers the request they saw (<see cref="ApprovalBody.AtMs"/>). Between the look and the tap who asked can take it back and ask for
/// something else for the same conversation, and that must not get the answer.
/// </summary>
public class AnsweredRequestTests
{
    private static readonly TestIdentity Admin = new();
    private readonly TestChannel _hikers = new("Hikers");
    private readonly TestChannel _ridge = new("Ridge");

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task AskedAgainWithAnotherPeerNumber_TheAnswerToTheFirst_IsRefused_AndChangesNothing()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss, radio) = (await host.AsAsync(), await host.AsAsync(Admin), new TestIdentity());
        var message = ann.With(radio);
        await ann.AskAsync(Broadcast, [message], peerNode: "!00002601");
        var seen = Assert.Single((await boss.OverviewAsync()).Requests);
        await ann.WithdrawAsync(Broadcast, message.Id);
        await ann.AskAsync(Broadcast, [message], peerNode: "!00002602");

        await AssertRefused(host, boss, message.Id, seen.AtMs);
        foreach (var to in new uint[] { 0x2601, 0x2602, radio.Node }) Assert.False(await host.MayBroadcastAsync(ann.Identity, to));
        Assert.Equal(ApprovalStates.Pending, await ann.StateAsync(Broadcast, message));

        await boss.ApproveAsync(Broadcast, message.Id); // the list loaded again
        Assert.True(await host.MayBroadcastAsync(ann.Identity, 0x2602));
    }

    [Fact]
    public async Task AskedAgainWithAnotherBroadcastSide_TheAnswerToTheFirst_IsRefused_AndChangesNothing()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
        await ann.AskBroadcastAsync(_hikers);
        var seen = Assert.Single((await boss.OverviewAsync()).Requests);
        await ann.WithdrawAsync(Broadcast, _hikers.Direct);
        await ann.AskAsync(Broadcast, [_hikers.DirectProof(ann.Identity), _ridge.BroadcastProof(ann.Identity)], 1);

        await AssertRefused(host, boss, _hikers.Direct, seen.AtMs);
        await AssertRefused(host, boss, _hikers.Broadcast, seen.AtMs); // that side is in no request any more
        Assert.False(await host.MayBroadcastAsync(_hikers));
        Assert.False(await host.MayBroadcastAsync(_ridge));
    }

    [Fact]
    public async Task WhileARequestIsOpen_AnAnswerWithoutItsTime_IsRefused_AlsoOneMeantForAnEarlierNo()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
        await ann.AskBroadcastAsync(_hikers, 1);
        var first = Assert.Single((await boss.OverviewAsync()).Requests).AtMs;
        foreach (var wrong in new long?[] { null, 0, first - 1, first + 1 }) await AssertRefused(host, boss, _hikers.Direct, wrong);
        Assert.Equal(HttpStatusCode.OK, (await boss.TryDenyAsync(Broadcast, _hikers.Direct, first)).StatusCode);

        // The admin has the no before them and wants to change it. Meanwhile Ann asks with another number.
        await ann.AskBroadcastAsync(_hikers, 2);
        await AssertRefused(host, boss, _hikers.Direct, null);
        Assert.False(await host.MayBroadcastAsync(_hikers));
    }

    [Fact]
    public async Task WithoutAnOpenRequest_AnEarlierNoIsChangedByItsOwnTime_AndARequestThatIsGoneIsNotAnswered()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
        await ann.AskBroadcastAsync(_hikers);
        var seen = Assert.Single((await boss.OverviewAsync()).Requests).AtMs;
        await ann.WithdrawAsync(Broadcast, _hikers.Direct);
        await AssertRefused(host, boss, _hikers.Direct, seen); // taken back, and never answered before

        await ann.AskBroadcastAsync(_hikers);
        var no = Assert.Single((await boss.DenyAsync(Broadcast, _hikers.Direct)).Decisions).AtMs;
        await AssertRefused(host, boss, _hikers.Direct, seen); // a no is there, but the answer names a request
        Assert.Equal((409, ServicesErrors.Changed), await TestHost.ErrorOf(await boss.TryApproveAsync(Broadcast, _hikers.Direct, null)));
        Assert.Equal(HttpStatusCode.OK, (await boss.TryApproveAsync(Broadcast, _hikers.Direct, no)).StatusCode);
        Assert.True(await host.MayBroadcastAsync(_hikers));
    }

    [Fact]
    public async Task ANoThatAnotherAdminHasReplaced_IsNotTheOneThatGetsTheYes()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss, radio) = (await host.AsAsync(), await host.AsAsync(Admin), new TestIdentity());
        var message = ann.With(radio);
        await ann.AskAsync(Broadcast, [message], peerNode: "!00002601");
        var first = Assert.Single((await boss.DenyAsync(Broadcast, message.Id)).Decisions).AtMs; // what one admin looks at
        await ann.AskAsync(Broadcast, [message], peerNode: "!00002602");
        await boss.DenyAsync(Broadcast, message.Id); // another admin's no, to another number

        Assert.Equal((409, ServicesErrors.Changed), await TestHost.ErrorOf(await boss.TryApproveAsync(Broadcast, message.Id, first)));
        foreach (var to in new uint[] { 0x2601, 0x2602, radio.Node }) Assert.False(await host.MayBroadcastAsync(ann.Identity, to));
    }

    [Fact]
    public async Task TakingBackWithdrawingAndEnding_NeedNoTime_AndIgnoreOne()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
        await ann.AskBroadcastAsync(_hikers);
        Assert.Equal(HttpStatusCode.OK, (await ann.PostAsync(ServicesRoutes.ApprovalRequestsWithdraw, new ApprovalBody(Broadcast, _hikers.Direct, 7))).StatusCode);
        Assert.Empty((await boss.OverviewAsync()).Requests);

        await boss.AskBroadcastAsync(_hikers);
        Assert.Equal(HttpStatusCode.OK, (await boss.PostAsync(ServicesRoutes.ApprovalsAdminWithdraw, new ApprovalBody(Broadcast, _hikers.Direct, 7))).StatusCode);
        Assert.False(await host.MayBroadcastAsync(_hikers));

        var message = boss.With(ann.Identity);
        await boss.AskAsync(History, [message]);
        Assert.Equal(HttpStatusCode.OK, (await ann.PostAsync(ServicesRoutes.ApprovalEnd, new ApprovalBody(History, message.Id, 7))).StatusCode);
        Assert.Empty(await host.Approvals.GetApprovedAsync(History));
    }

    [Fact]
    public async Task NoTwoRequests_HaveTheSameTime_InOneMillisecond_AfterAWithdrawal_OrWhenTheClockGoesBack()
    {
        var clock = new Clock();
        await using var host = await TestHost.StartAsync([Admin], configure: b => b.Services.AddSingleton<TimeProvider>(clock));
        var (ann, bob, boss) = (await host.AsAsync(), await host.AsAsync(), await host.AsAsync(Admin));
        var times = new List<long>();
        async Task AskAsync(Who who)
        {
            await who.AskBroadcastAsync(_hikers);
            times.Add(Assert.Single((await boss.OverviewAsync()).Requests, r => r.What == Broadcast).AtMs);
            await who.WithdrawAsync(Broadcast, _hikers.Direct);
        }

        await AskAsync(ann);
        await AskAsync(ann);
        await AskAsync(bob);
        clock.Now -= TimeSpan.FromSeconds(5);
        await AskAsync(ann);
        Assert.Equal(times.Order().Distinct(), times); // each later than the one before

        // Open side by side as well.
        await ann.AskAsync(History, [_hikers.DirectProof(ann.Identity)]);
        await bob.AskAsync(History, [_ridge.DirectProof(bob.Identity)]);
        var open = (await boss.OverviewAsync()).Requests;
        Assert.True(open[1].AtMs > open[0].AtMs && open[0].AtMs > times[^1]);

        clock.Now += TimeSpan.FromMinutes(1);
        await AskAsync(bob);
        Assert.Equal(clock.Now.ToUnixTimeMilliseconds(), times[^1]); // and the real time when nothing stands against it
    }

    /// <summary>Both answers are 409 <c>changed</c>, and the list is as it was.</summary>
    private static async Task AssertRefused(TestHost host, Who boss, string conversation, long? atMs)
    {
        var before = await (await boss.GetAsync(ServicesRoutes.ApprovalsAdmin)).Content.ReadAsStringAsync();
        host.Notifier.Clear();
        Assert.Equal((409, ServicesErrors.Changed), await TestHost.ErrorOf(await boss.TryApproveAsync(Broadcast, conversation, atMs)));
        Assert.Equal((409, ServicesErrors.Changed), await TestHost.ErrorOf(await boss.TryDenyAsync(Broadcast, conversation, atMs)));
        Assert.Equal(before, await (await boss.GetAsync(ServicesRoutes.ApprovalsAdmin)).Content.ReadAsStringAsync());
        Assert.Empty(host.Notifier.ApprovalChanged);
        Assert.Empty(host.Notifier.AdminChanged);
    }
}
