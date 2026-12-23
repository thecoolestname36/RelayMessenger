using System.Net;
using RelayMessenger.Shared.Services;
using static RelayMessenger.Shared.Services.ApprovalKinds;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>An admin removes a no from the list: it is as if nobody had ever asked, and nothing is approved by it (docs/approvals-contract.md §4).</summary>
public class ForgetTests
{
    private static readonly TestIdentity Admin = new();
    private readonly TestChannel _hikers = new("Hikers");
    private readonly TestChannel _ridge = new("Ridge");

    [Theory]
    [InlineData(true)]  // an approval that was taken back
    [InlineData(false)] // a request that was denied
    public async Task ANoThatIsForgotten_LeavesTheList_ReadsAsNeverAsked_AndApprovesNothing_AlsoAfterARestart(bool takenBack)
    {
        var dir = Directory.CreateTempSubdirectory("access-forget-").FullName;
        try
        {
            await using (var host = await TestHost.StartAsync([Admin], dir: dir))
            {
                var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
                foreach (var channel in new[] { _hikers, _ridge })
                {
                    await ann.AskBroadcastAsync(channel, 3);
                    if (takenBack) await boss.ApproveAsync(Broadcast, channel.Direct);
                    if (takenBack) await boss.TakeBackAsync(Broadcast, channel.Direct);
                    else await boss.DenyAsync(Broadcast, channel.Direct);
                }
                Assert.Equal(ApprovalStates.Denied, await ann.StateAsync(Broadcast, _hikers.DirectProof(ann.Identity)));

                var left = await boss.ForgetAsync(Broadcast, _hikers.Direct);

                Assert.Equal(_ridge.Direct, Assert.Single(left.Decisions).Conversations[0]); // the other one stays
                Assert.Equal(ApprovalStates.None, await ann.StateAsync(Broadcast, _hikers.DirectProof(ann.Identity)));
                Assert.False(await host.MayBroadcastAsync(_hikers));
            }
            await using (var host = await TestHost.StartAsync([Admin], dir: dir))
            {
                var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
                Assert.Equal(_ridge.Direct, Assert.Single((await boss.OverviewAsync()).Decisions).Conversations[0]);
                Assert.False(await host.MayBroadcastAsync(_hikers));

                await ann.AskBroadcastAsync(_hikers, 5); // and anybody may ask, as at first
                Assert.Equal(5, Assert.Single((await boss.OverviewAsync()).Requests).Number);
            }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task AnApprovalAndAnOpenRequest_AreNeverForgotten()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
        await boss.AskBroadcastAsync(_hikers);
        await ann.AskBroadcastAsync(_ridge);
        await boss.DenyAsync(Broadcast, _ridge.Direct);
        var no = Assert.Single((await boss.OverviewAsync()).Decisions, d => !d.Approved).AtMs;
        await ann.AskBroadcastAsync(_ridge); // asked again: the no still stands beside it

        await boss.ForgetAsync(Broadcast, _hikers.Direct);
        Assert.Equal(HttpStatusCode.OK, (await boss.TryForgetAsync(Broadcast, _ridge.Direct, no)).StatusCode);

        Assert.True(await host.MayBroadcastAsync(_hikers));
        var now = await boss.OverviewAsync();
        Assert.True(Assert.Single(now.Decisions).Approved);
        Assert.Equal(_ridge.Direct, Assert.Single(now.Requests).Conversations[0]);
        Assert.Equal(ApprovalStates.Pending, await ann.StateAsync(Broadcast, _ridge.DirectProof(ann.Identity)));
    }

    [Fact]
    public async Task OnlyAnAdminForgets_OnlyTheNoTheySaw_AndTwiceIsNoError()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var (ann, boss) = (await host.AsAsync(), await host.AsAsync(Admin));
        await boss.AskBroadcastAsync(_hikers);
        await boss.TakeBackAsync(Broadcast, _hikers.Direct);
        var first = Assert.Single((await boss.OverviewAsync()).Decisions).AtMs;

        Assert.Equal(HttpStatusCode.Forbidden, (await ann.TryForgetAsync(Broadcast, _hikers.Direct, first)).StatusCode);

        await boss.AskBroadcastAsync(_hikers); // another admin approves it and takes it back once more
        await boss.TakeBackAsync(Broadcast, _hikers.Direct);
        Assert.Equal((409, ServicesErrors.Changed), await TestHost.ErrorOf(await boss.TryForgetAsync(Broadcast, _hikers.Direct, first)));
        Assert.Single((await boss.OverviewAsync()).Decisions);

        var second = Assert.Single((await boss.OverviewAsync()).Decisions).AtMs;
        Assert.Equal(HttpStatusCode.OK, (await boss.TryForgetAsync(Broadcast, _hikers.Direct, second)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await boss.TryForgetAsync(Broadcast, _hikers.Direct, second)).StatusCode);
        Assert.Empty((await boss.OverviewAsync()).Decisions);
    }
}
