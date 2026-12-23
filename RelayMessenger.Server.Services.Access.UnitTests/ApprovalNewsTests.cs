using RelayMessenger.Shared.Services;
using static RelayMessenger.Shared.Services.ApprovalKinds;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>Who is told what over the hub: the asker, everyone who watches the conversation, and the admins.</summary>
public class ApprovalNewsTests
{
    private static readonly TestIdentity Admin = new();
    private readonly TestChannel _hikers = new("Hikers");

    [Fact]
    public async Task EachStep_IsToldForEachSide_AndToTheAsker_WithTheNumberOfAnApproval()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var asker = ann.Identity.Key;
        var boss = await host.AsAsync(Admin);
        (ApprovalNews, string?)[] Both(string state, int? number, string? who)
            => [(new(Broadcast, _hikers.Direct, state, number), who), (new(Broadcast, _hikers.Broadcast, state, number), who)];

        await ann.AskBroadcastAsync(_hikers, 3);
        Assert.Equal(Both(ApprovalStates.Pending, null, asker), host.Notifier.ApprovalChanged);
        Assert.Equal([1], host.Notifier.AdminChanged);

        host.Notifier.Clear();
        await ann.WithdrawAsync(Broadcast, _hikers.Direct);
        Assert.Equal(Both(ApprovalStates.None, null, asker), host.Notifier.ApprovalChanged);
        Assert.Equal([0], host.Notifier.AdminChanged);

        await ann.AskBroadcastAsync(_hikers, 3);
        host.Notifier.Clear();
        await boss.DenyAsync(Broadcast, _hikers.Direct);
        Assert.Equal(Both(ApprovalStates.Denied, null, asker), host.Notifier.ApprovalChanged);
        Assert.Equal([0], host.Notifier.AdminChanged);

        await ann.AskBroadcastAsync(_hikers, 3);
        host.Notifier.Clear();
        await boss.ApproveAsync(Broadcast, _hikers.Direct);
        Assert.Equal(Both(ApprovalStates.Approved, 3, asker), host.Notifier.ApprovalChanged);
        Assert.Equal([0], host.Notifier.AdminChanged);

        host.Notifier.Clear();
        await boss.TakeBackAsync(Broadcast, _hikers.Direct);
        Assert.Equal(Both(ApprovalStates.Denied, null, null), host.Notifier.ApprovalChanged);
        Assert.Empty(host.Notifier.AdminChanged); // no request came or went
    }

    [Fact]
    public async Task AForgottenNo_IsToldForEachSide_AsNeverAsked()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var boss = await host.AsAsync(Admin);
        await boss.AskBroadcastAsync(_hikers, 3);
        await boss.TakeBackAsync(Broadcast, _hikers.Direct);
        host.Notifier.Clear();
        await boss.ForgetAsync(Broadcast, _hikers.Direct);
        Assert.Equal([(new ApprovalNews(Broadcast, _hikers.Direct, ApprovalStates.None), null), (new(Broadcast, _hikers.Broadcast, ApprovalStates.None), null)], host.Notifier.ApprovalChanged);
        Assert.Empty(host.Notifier.AdminChanged); // no request came or went
    }

    [Fact]
    public async Task AnEndedHistory_IsToldToTheOther()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var boss = await host.AsAsync(Admin);
        var message = boss.With(new TestIdentity());
        await boss.AskAsync(History, [message]);
        host.Notifier.Clear();
        await boss.EndAsync(message.Id);
        Assert.Equal([(new ApprovalNews(History, message.Id, ApprovalStates.None), null)], host.Notifier.ApprovalChanged);
    }

    [Fact]
    public async Task AnAsker_IsToldOnlyAboutTheSidesTheyProved()
    {
        await using var host = await TestHost.StartAsync([Admin]);
        var ann = await host.AsAsync();
        var boss = await host.AsAsync(Admin);
        await boss.AskBroadcastAsync(_hikers); // now the server knows both sides
        host.Notifier.Clear();
        await ann.AskAsync(History, [_hikers.DirectProof(ann.Identity)]);
        Assert.Equal([(new(History, _hikers.Direct, ApprovalStates.Pending), ann.Identity.Key), (new ApprovalNews(History, _hikers.Broadcast, ApprovalStates.Pending), null)],
            host.Notifier.ApprovalChanged);
    }
}
