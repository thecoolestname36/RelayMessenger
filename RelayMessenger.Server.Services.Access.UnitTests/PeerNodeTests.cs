using System.Net;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;
using static RelayMessenger.Shared.Services.ApprovalKinds;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>
/// A radio before firmware 2.8 has a node number that does not follow from its key. The asker names it, the admin sees it and approves it, and
/// it counts for that key and nobody else.
/// </summary>
public class PeerNodeTests
{
    private const uint Mac = 0x00002601;
    private const uint OtherMac = 0x00002602;
    private static readonly TestIdentity Admin = new();
    private readonly TestIdentity _radio = new();

    private static string Text(uint node) => "!" + node.ToString("x8");

    /// <summary>Ann's conversation with the radio, approved with <paramref name="number"/> for it.</summary>
    private async Task<(Who Ann, Who Boss, string Message)> ApprovedAsync(TestHost host, uint? number = Mac)
    {
        var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
        await ann.AskAsync(Broadcast, [ann.With(_radio)], peerNode: number is { } n ? Text(n) : null);
        await boss.ApproveAsync(Broadcast, ann.With(_radio).Id);
        return (ann, boss, ann.With(_radio).Id);
    }

    [Fact]
    public async Task ANamedNumber_IsApprovedWithTheConversation_BesideTheKeysOwn()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        Assert.Equal(new ApprovalStatus(ann.With(_radio).Id, ApprovalStates.Pending, ByMe: true), await ann.AskAsync(Broadcast, [ann.With(_radio)], peerNode: Text(Mac)));
        Assert.Equal("!00002601", Assert.Single((await boss.OverviewAsync()).Requests).PeerNode); // the admin sees what they approve
        Assert.False(await host.MayBroadcastAsync(ann.Identity, Mac));

        Assert.Equal(["!00002601"], Assert.Single((await boss.ApproveAsync(Broadcast, ann.With(_radio).Id)).Decisions).PeerNodes!);
        Assert.True(await host.MayBroadcastAsync(ann.Identity, Mac));
        Assert.True(await host.MayBroadcastAsync(ann.Identity, _radio.Node)); // the radio's number once it runs 2.8
        Assert.False(await host.MayBroadcastAsync(ann.Identity, OtherMac));
        Assert.Equal([new ApprovalStatus(ann.With(_radio).Id, ApprovalStates.Approved, PeerNode: "!00002601")], await ann.StatusAsync(Broadcast, ann.With(_radio)));
    }

    [Fact]
    public async Task WithoutANamedNumber_OnlyTheKeysOwnIsAllowed()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss, message) = await ApprovedAsync(host, number: null);
        Assert.NotEqual(Mac, _radio.Node);
        Assert.False(await host.MayBroadcastAsync(ann.Identity, Mac));
        Assert.False(await host.MayBroadcastAsync(ann.Identity, _radio.Node ^ 1)); // one bit off is another node
        Assert.True(await host.MayBroadcastAsync(ann.Identity, _radio.Node));
        Assert.Null(Assert.Single((await boss.OverviewAsync()).Decisions).PeerNodes);
        Assert.Equal(new ApprovalStatus(message, ApprovalStates.Approved), Assert.Single(await ann.StatusAsync(Broadcast, ann.With(_radio))));
    }

    [Fact]
    public async Task TheNumberOfTheKeyItself_IsNotKept_AndChangesNothing()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await ann.AskAsync(Broadcast, [ann.With(_radio)], peerNode: Text(_radio.Node));
        Assert.Null(Assert.Single((await boss.OverviewAsync()).Requests).PeerNode);
        await boss.ApproveAsync(Broadcast, ann.With(_radio).Id);
        Assert.Null(Assert.Single((await boss.OverviewAsync()).Decisions).PeerNodes);
        Assert.Equal(ApprovalStates.Approved, (await ann.AskAsync(Broadcast, [ann.With(_radio)], peerNode: Text(_radio.Node))).State);
        Assert.Empty((await boss.OverviewAsync()).Requests);
    }

    [Fact]
    public async Task ANumber_CountsForItsKeyAlone_AndForNobodyWhoOnlyLooksLikeOneOfTheTwo()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, _, _) = await ApprovedAsync(host);

        // The other direction: Mac is the radio's number, not Ann's.
        Assert.False(await host.MayBroadcastAsync(_radio, Mac));
        Assert.True(await host.MayBroadcastAsync(_radio, ann.Identity.Node));

        Assert.False(await host.MayBroadcastAsync(new TestIdentity(), Mac));
        Assert.False(await host.MayBroadcastAsync(Admin, Mac));
        Assert.False(await host.MayBroadcastAsync(ann.Identity.CollidingKey(), Mac)); // Ann's node number, not her key
        Assert.False(await host.MayBroadcastAsync(_radio.CollidingKey(), Mac));
    }

    [Fact]
    public async Task EachOfTheTwo_NamesTheOthers_AndSeesTheOthers()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, bob, boss) = (await host.AsAsync(), await host.AsAsync(), await host.AsAsync(Admin));
        var message = ann.With(bob.Identity);
        await ann.AskAsync(Broadcast, [message], peerNode: Text(Mac));
        await boss.ApproveAsync(Broadcast, message.Id);
        await bob.AskAsync(Broadcast, [message], peerNode: Text(OtherMac));
        await boss.ApproveAsync(Broadcast, message.Id);

        Assert.True(await host.MayBroadcastAsync(ann.Identity, Mac)); // the first is still there
        Assert.True(await host.MayBroadcastAsync(bob.Identity, OtherMac));
        Assert.False(await host.MayBroadcastAsync(ann.Identity, OtherMac));
        Assert.False(await host.MayBroadcastAsync(bob.Identity, Mac));
        Assert.Equal(Text(Mac), Assert.Single(await ann.StatusAsync(Broadcast, message)).PeerNode);
        Assert.Equal(Text(OtherMac), Assert.Single(await bob.StatusAsync(Broadcast, message)).PeerNode);
        Assert.Equal([Text(Mac), Text(OtherMac)], Assert.Single((await boss.OverviewAsync()).Decisions).PeerNodes!.Order());
    }

    [Fact]
    public async Task AnotherNumber_IsANewRequest_WhileWhatWasApprovedHolds_AndTakesItsPlaceWithTheYes()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss, message) = await ApprovedAsync(host);
        host.Notifier.Clear();

        var asked = await ann.AskAsync(Broadcast, [ann.With(_radio)], peerNode: Text(OtherMac));
        Assert.Equal((ApprovalStates.Pending, true, Text(Mac)), (asked.State, asked.ByMe, asked.PeerNode)); // the number that is approved, not the one asked for
        Assert.Contains((new ApprovalNews(Broadcast, message, ApprovalStates.Pending), ann.Identity.Key), host.Notifier.ApprovalChanged);
        Assert.True(await host.MayBroadcastAsync(ann.Identity, Mac));
        Assert.True(await host.MayBroadcastAsync(ann.Identity, _radio.Node));
        Assert.False(await host.MayBroadcastAsync(ann.Identity, OtherMac));

        await boss.ApproveAsync(Broadcast, message);
        Assert.True(await host.MayBroadcastAsync(ann.Identity, OtherMac));
        Assert.True(await host.MayBroadcastAsync(ann.Identity, _radio.Node));
        Assert.False(await host.MayBroadcastAsync(ann.Identity, Mac)); // one number for each key
        Assert.Equal([Text(OtherMac)], Assert.Single((await boss.OverviewAsync()).Decisions).PeerNodes!);
        Assert.Empty((await boss.OverviewAsync()).Requests);
        Assert.Equal(ApprovalStates.Approved, (await ann.AskAsync(Broadcast, [ann.With(_radio)], peerNode: Text(OtherMac))).State); // covered now
        Assert.Equal(ApprovalStates.Approved, (await ann.AskAsync(Broadcast, [ann.With(_radio)])).State);
    }

    [Fact]
    public async Task TakingThatRequestBack_LeavesTheApproval()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, _, message) = await ApprovedAsync(host);
        await ann.AskAsync(Broadcast, [ann.With(_radio)], peerNode: Text(OtherMac));
        Assert.Equal(HttpStatusCode.OK, (await ann.WithdrawAsync(Broadcast, message)).StatusCode);
        Assert.Equal(new ApprovalStatus(message, ApprovalStates.Approved, PeerNode: Text(Mac)), Assert.Single(await ann.StatusAsync(Broadcast, ann.With(_radio))));
        Assert.True(await host.MayBroadcastAsync(ann.Identity, Mac));
    }

    [Fact]
    public async Task ANoToAnotherNumber_DeniesTheConversation()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss, message) = await ApprovedAsync(host);
        await ann.AskAsync(Broadcast, [ann.With(_radio)], peerNode: Text(OtherMac));
        await boss.DenyAsync(Broadcast, message);

        Assert.Equal(new ApprovalStatus(message, ApprovalStates.Denied), Assert.Single(await ann.StatusAsync(Broadcast, ann.With(_radio))));
        foreach (var to in new[] { Mac, OtherMac, _radio.Node }) Assert.False(await host.MayBroadcastAsync(ann.Identity, to));
        Assert.False(await host.MayBroadcastAsync(_radio, ann.Identity.Node));
        Assert.Equal([(Broadcast, message)], host.Rule.Gone.Select(g => (g.What, Assert.Single(g.Sides)))); // an approval went, and the modules hear of it
        Assert.Empty((await boss.OverviewAsync()).Requests);

        // The admin turns it into a yes, for the numbers their list shows.
        var no = Assert.Single((await boss.OverviewAsync()).Decisions);
        Assert.Equal((false, Text(OtherMac)), (no.Approved, Assert.Single(no.PeerNodes!)));
        await boss.ApproveAsync(Broadcast, message);
        Assert.True(await host.MayBroadcastAsync(ann.Identity, OtherMac));
        Assert.False(await host.MayBroadcastAsync(ann.Identity, Mac));
    }

    [Fact]
    public async Task AfterANo_ARequestApprovesItsOwnNumberAndNoEarlierOne()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss, message) = await ApprovedAsync(host);
        await boss.TakeBackAsync(Broadcast, message);
        Assert.False(await host.MayBroadcastAsync(ann.Identity, Mac));
        await ann.AskAsync(Broadcast, [ann.With(_radio)]);
        await boss.ApproveAsync(Broadcast, message);
        Assert.False(await host.MayBroadcastAsync(ann.Identity, Mac)); // the request the admin saw named none
        Assert.True(await host.MayBroadcastAsync(ann.Identity, _radio.Node));
    }

    [Fact]
    public async Task AnAdminsOwnRequest_IsApprovedAtOnce_WithItsNumber_AndTheOthersAreTold()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var boss = await host.AsAsync(Admin);
        var message = boss.With(_radio);
        Assert.Equal(new ApprovalStatus(message.Id, ApprovalStates.Approved, PeerNode: Text(Mac)), await boss.AskAsync(Broadcast, [message], peerNode: Text(Mac)));
        host.Notifier.Clear();
        Assert.Equal(Text(OtherMac), (await boss.AskAsync(Broadcast, [message], peerNode: Text(OtherMac))).PeerNode);
        Assert.True(await host.MayBroadcastAsync(Admin, OtherMac));
        Assert.False(await host.MayBroadcastAsync(Admin, Mac));
        Assert.Equal([(new ApprovalNews(Broadcast, message.Id, ApprovalStates.Approved), null)], host.Notifier.ApprovalChanged); // approved as before, and to be fetched again
    }

    [Fact]
    public async Task ANumber_SurvivesARestart()
    {
        var dir = Directory.CreateTempSubdirectory("access-peernode-").FullName;
        try
        {
            TestIdentity ann;
            await using (var host = await TestHost.StartAsync([Admin], dir: dir)) ann = (await ApprovedAsync(host)).Ann.Identity;
            await using var again = await TestHost.StartAsync([Admin], dir: dir);
            Assert.True(await again.MayBroadcastAsync(ann, Mac));
            Assert.True(await again.MayBroadcastAsync(ann, _radio.Node));
            Assert.False(await again.MayBroadcastAsync(_radio, Mac));
            Assert.False(await again.MayBroadcastAsync(ann, OtherMac));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task ABadNumber_OrOneWhereNoneBelongs_IsABadRequest()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        var hikers = new TestChannel("Hikers");
        foreach (var bad in new[] { "", "!", "00002601", "!2601", "!0000260g", "!0000ABCD", "!000026010", " !0002601", "!+0002601", Text(0), Text(1), Text(3), Text(MeshNodeNumber.Broadcast) })
        {
            Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await ann.TryAskAsync(Broadcast, [ann.With(_radio)], peerNode: bad)));
            Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await boss.TryAskAsync(Broadcast, [boss.With(_radio)], peerNode: bad)));
        }
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await ann.TryAskAsync(History, [ann.With(_radio)], peerNode: Text(Mac))));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await ann.TryAskAsync(Notifications, [ann.With(_radio)], peerNode: Text(Mac))));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await ann.TryAskAsync(Broadcast, hikers.BothSides(ann.Identity), 1, peerNode: Text(Mac))));
        Assert.Empty((await boss.OverviewAsync()).Requests);
        Assert.Empty((await boss.OverviewAsync()).Decisions);
        Assert.Equal((403, ServicesErrors.Forbidden),
            await TestHost.ErrorOf(await ann.TryAskAsync(Broadcast, [boss.With(_radio)], peerNode: Text(Mac)))); // not one of the two: nobody else's number to name
    }
}
