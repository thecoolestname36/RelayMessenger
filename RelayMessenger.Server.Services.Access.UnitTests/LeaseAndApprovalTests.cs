using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using RelayMessenger.Server.Services.Access.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>
/// The Access half of the relay's <c>LeaseAndApprovalTests</c>: requests, approval, denial, revoke and the admin inbox
/// (leases moved to History: approval grants trust only, and there is no auto-approve).
/// </summary>
public class LeaseAndApprovalTests
{
    private static readonly TestChannel Hiking = new("Hiking");
    private static readonly TestChannel Camping = new("Camping");

    [Fact]
    public async Task AnonymousIsTheDefault_AndApprovalIsCheckedAtRequestTime_NotOnlyAtLogin()
    {
        var admin = new TestIdentity();
        await using var host = await TestHost.StartAsync([admin]);
        var alice = await host.AsAsync(new TestIdentity());
        var boss = await host.AsAsync(admin);
        Assert.Equal(ServicesAccess.Anonymous, (await alice.MeAsync()).Access);
        Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await alice.GetAsync("/test/approved")));

        await alice.AskAsync(Hiking, label: "Alice");
        Assert.Equal(HttpStatusCode.OK, (await boss.ApproveAsync(alice.Identity.Key)).StatusCode); // behind the open token's back
        Assert.Equal(ServicesAccess.Approved, (await alice.MeAsync()).Access);
        Assert.Equal(HttpStatusCode.OK, (await alice.GetAsync("/test/approved")).StatusCode);

        await boss.RevokeAsync(alice.Identity.Key);
        Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await alice.GetAsync("/test/approved")));
    }

    [Fact]
    public async Task AccessRequest_OnePerIdentity_LabelCleaned_NonApprovedAndApprovedRules()
    {
        var admin = new TestIdentity();
        await using var host = await TestHost.StartAsync([admin]);
        var alice = await host.AsAsync(new TestIdentity());
        var boss = await host.AsAsync(admin);

        var first = await (await alice.AskAsync(Hiking, label: "  Al\u0001ice " + new string('x', 20))).Content.ReadFromJsonAsync<AccessMeResponse>(ServicesJson.Options);
        Assert.Equal(ServicesAccess.Anonymous, first!.Access);
        Assert.Equal(new AccessRequestState(AccessRequestStates.Pending, ServicesModules.History, Hiking.Id), first.Request);
        await alice.AskAsync(Camping, ServicesModules.Push, "Alice"); // replaces

        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await alice.AskAsync(Hiking, label: new string('x', ServicesLimits.MaxLabelLength + 1)))); // the contract caps it
        var pending = Assert.Single((await boss.OverviewAsync()).Requests);
        Assert.Equal((Camping.Id, ServicesModules.Push, "Alice"), (pending.Subject, pending.Module, pending.Label));
        Assert.Equal(alice.Identity.Key, pending.Key);
        Assert.Equal("!" + alice.Identity.Node.ToString("x8"), pending.Node);
        Assert.False(pending.NodeCollides);

        var longLabel = AccessRequestList.CleanLabel("  Al\u0001ice " + new string('x', 60));
        Assert.Equal(ServicesLimits.MaxLabelLength, longLabel.Length);
        Assert.StartsWith("Alice", longLabel);

        // A bad module or subject is a bad request.
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await alice.AskAsync(Hiking, "mail")));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await alice.AskAsync("not a conversation")));
        var peer = new TestIdentity();
        Assert.Equal(HttpStatusCode.OK, (await alice.AskAsync(KeyedConversationId.Direct(alice.Identity.PublicKey, peer.PublicKey).ToString())).StatusCode);

        // The status only shows the asker's own request.
        var other = await host.AsAsync(new TestIdentity());
        Assert.Null((await other.MeAsync()).Request);

        // An approved identity does not request.
        await boss.ApproveAsync(alice.Identity.Key);
        Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await alice.AskAsync(Hiking)));
    }

    [Fact]
    public async Task ARequest_ForAChannelTheCallerIsNotIn_IsRefused()
    {
        await using var host = await TestHost.StartAsync();
        var alice = await host.AsAsync(new TestIdentity());
        var other = new TestIdentity();

        // No certificate; a certificate of someone else; a certificate of another channel; a keyless channel; junk.
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await alice.AskAsync(Hiking.Id)));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await alice.AskAsync(Hiking.Id, Hiking.Certificate(other))));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await alice.AskAsync(Hiking.Id, Camping.Certificate(alice.Identity))));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await alice.AskAsync(Hiking.Id, "AAAA")));
        var keyless = KeyedConversationId.Channel("Open", 0x42, ChannelKeyId.Keyless).ToString();
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await alice.AskAsync(keyless, Hiking.Certificate(alice.Identity))));
        Assert.Null((await alice.MeAsync()).Request); // nothing was filed

        Assert.Equal(HttpStatusCode.OK, (await alice.AskAsync(Hiking)).StatusCode); // its own certificate passes
    }

    [Fact]
    public async Task ARequest_ForADmTheCallerIsNotIn_IsRefused()
    {
        await using var host = await TestHost.StartAsync();
        var alice = await host.AsAsync(new TestIdentity());
        var bob = new TestIdentity();
        var carol = new TestIdentity();

        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await alice.AskAsync(KeyedConversationId.Direct(bob.PublicKey, carol.PublicKey).ToString())));
        Assert.Null((await alice.MeAsync()).Request);

        Assert.Equal(HttpStatusCode.OK, (await alice.AskAsync(KeyedConversationId.Direct(carol.PublicKey, alice.Identity.PublicKey).ToString())).StatusCode);
    }

    [Fact]
    public async Task ARequestsCertificate_IsReturnedToAdmins()
    {
        var admin = new TestIdentity();
        await using var host = await TestHost.StartAsync([admin]);
        var alice = await host.AsAsync(new TestIdentity());
        var bob = await host.AsAsync(new TestIdentity());
        var boss = await host.AsAsync(admin);
        await alice.AskAsync(Hiking, label: "Alice");
        await bob.AskAsync(KeyedConversationId.Direct(bob.Identity.PublicKey, alice.Identity.PublicKey).ToString(), label: "Bob");

        var requests = (await boss.OverviewAsync()).Requests.ToDictionary(r => r.Key);
        Assert.Equal(Hiking.Certificate(alice.Identity), requests[alice.Identity.Key].Proof);
        Assert.Null(requests[bob.Identity.Key].Proof); // a DM needs none
    }

    [Fact]
    public async Task PendingRequestsAreNudgedToAdmins_ThroughTheHubNotifier()
    {
        var admin = new TestIdentity();
        await using var host = await TestHost.StartAsync([admin]);
        var alice = await host.AsAsync(new TestIdentity());
        var boss = await host.AsAsync(admin);

        await alice.AskAsync(Hiking, label: "Alice");
        Assert.Equal([1], host.Notifier.AdminChanged);
        await boss.DenyAsync(alice.Identity.Key);
        Assert.Equal([1, 0], host.Notifier.AdminChanged);
        Assert.Equal([alice.Identity.Key], host.Notifier.AccessChanged); // the key's group hears its own decision
    }

    [Fact]
    public async Task AccessRequest_CapIsConfigurable_AndAFullListAnswersBusy()
    {
        await using var host = await TestHost.StartAsync(maxRequests: 2);
        var a = await host.AsAsync(new TestIdentity());
        var b = await host.AsAsync(new TestIdentity());
        var c = await host.AsAsync(new TestIdentity());
        Assert.Equal(HttpStatusCode.OK, (await a.AskAsync(Hiking, label: "x")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await b.AskAsync(Hiking, label: "x")).StatusCode);
        Assert.Equal((429, ServicesErrors.Busy), await TestHost.ErrorOf(await c.AskAsync(Hiking, label: "x")));
        Assert.Equal(HttpStatusCode.OK, (await a.AskAsync(Camping, label: "x")).StatusCode); // replacing its own is fine
    }

    [Fact]
    public void AccessRequests_DefaultCapIs100_AndBadValuesFallBackToIt()
    {
        foreach (var cap in new[] { ServicesLimits.MaxAccessRequests, 0, -5 })
        {
            var list = new AccessRequestList(cap);
            for (var i = 0; i < 100; i++) Assert.True(list.Submit(new PendingRequest("k" + i, 1, "", ServicesModules.History, Hiking.Id, i, null)));
            Assert.False(list.Submit(new PendingRequest("k100", 1, "", ServicesModules.History, Hiking.Id, 100, null)));
            Assert.True(list.Submit(new PendingRequest("k5", 1, "", ServicesModules.History, Camping.Id, 101, null)));
        }
    }

    [Fact]
    public async Task Deny_IsVisibleToTheRequester_UntilItAsksAgain()
    {
        var admin = new TestIdentity();
        await using var host = await TestHost.StartAsync([admin]);
        var alice = await host.AsAsync(new TestIdentity());
        var boss = await host.AsAsync(admin);
        await alice.AskAsync(Hiking, label: "Alice");

        var overview = await boss.OverviewAsync();
        Assert.Equal("Alice", Assert.Single(overview.Requests).Label);
        Assert.Equal(HttpStatusCode.OK, (await boss.DenyAsync(alice.Identity.Key)).StatusCode);
        Assert.Empty((await boss.OverviewAsync()).Requests);
        Assert.Equal(AccessRequestStates.Denied, (await alice.MeAsync()).Request!.State);

        var again = await (await alice.AskAsync(Hiking)).Content.ReadFromJsonAsync<AccessMeResponse>(ServicesJson.Options);
        Assert.Equal(AccessRequestStates.Pending, again!.Request!.State);
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await boss.DenyAsync("nope")));
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await boss.DenyAsync(new TestIdentity().Key))); // no request
    }

    [Fact]
    public async Task Approve_GrantsTrustOnly_TellsTheSubscribersAndTheKey_AndAFurtherApproveHasNoRequest()
    {
        var admin = new TestIdentity();
        await using var host = await TestHost.StartAsync([admin]);
        var alice = await host.AsAsync(new TestIdentity());
        var boss = await host.AsAsync(admin);
        await alice.AskAsync(Hiking, label: "Alice");

        var answer = await (await boss.ApproveAsync(alice.Identity.Key)).Content.ReadFromJsonAsync<AccessAdminOverview>(ServicesJson.Options);
        Assert.Empty(answer!.Requests);
        var entry = Assert.Single(answer.Approved);
        Assert.Equal((alice.Identity.Key, "!" + alice.Identity.Node.ToString("x8"), "Alice", "!" + admin.Node.ToString("x8")),
            (entry.Key, entry.Node, entry.Label, entry.By));

        Assert.Equal(ServicesAccess.Approved, (await alice.MeAsync()).Access);
        Assert.Null((await alice.MeAsync()).Request); // approval grants trust only: no lease, no request
        Assert.Equal([(alice.Identity.Key, alice.Identity.Node)], host.Subscriber.Approved);
        Assert.Contains(alice.Identity.Key, host.Notifier.AccessChanged);
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await boss.ApproveAsync(alice.Identity.Key)));
    }

    [Fact]
    public async Task Revoke_RemovesTrust_CallsEverySubscriber_EvenWhenOneFails_AndTellsTheKey()
    {
        var admin = new TestIdentity();
        await using var host = await TestHost.StartAsync([admin], failingSubscriber: true);
        var alice = await host.AsAsync(new TestIdentity());
        var boss = await host.AsAsync(admin);
        await alice.AskAsync(Hiking, label: "Alice");
        await boss.ApproveAsync(alice.Identity.Key);
        host.Notifier.AccessChanged.Clear();

        Assert.Empty((await (await boss.RevokeAsync(alice.Identity.Key)).Content.ReadFromJsonAsync<AccessAdminOverview>(ServicesJson.Options))!.Approved);
        var subscribers = host.Services.GetServices<RelayMessenger.Server.Services.Common.Access.IAccessSubscriber>().OfType<RecordingSubscriber>().ToArray();
        Assert.Equal(3, subscribers.Length);
        Assert.All(subscribers, s => Assert.Equal([(alice.Identity.Key, alice.Identity.Node)], s.Revoked));
        Assert.Equal([alice.Identity.Key], host.Notifier.AccessChanged);
        Assert.Equal(ServicesAccess.Anonymous, (await alice.MeAsync()).Access);

        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await boss.RevokeAsync(alice.Identity.Key))); // no longer approved
        Assert.Equal((400, ServicesErrors.BadRequest), await TestHost.ErrorOf(await boss.RevokeAsync(admin.Key))); // an admin key is configuration
    }

    [Fact]
    public async Task ARevoke_WhoseCallerGoesAway_IsStillFinished_InTheFileAndTheModules()
    {
        var admin = new TestIdentity();
        await using var host = await TestHost.StartAsync([admin]);
        var alice = await host.AsAsync(new TestIdentity());
        var boss = await host.AsAsync(admin);
        await alice.AskAsync(Hiking, label: "Alice");
        await boss.ApproveAsync(alice.Identity.Key);

        // The admin closes the tab as the first module is told.
        using var aborted = new CancellationTokenSource();
        host.Subscriber.OnRevoke = ct => { aborted.Cancel(); ct.ThrowIfCancellationRequested(); };
        try { await host.Services.GetRequiredService<Services.IAccessService>().RevokeAsync(alice.Identity.Key, aborted.Token); }
        catch (OperationCanceledException) { } // nobody reads the answer

        var subscribers = host.Services.GetServices<RelayMessenger.Server.Services.Common.Access.IAccessSubscriber>().OfType<RecordingSubscriber>();
        Assert.All(subscribers, s => Assert.Single(s.Revoked));
        Assert.DoesNotContain(alice.Identity.Key, File.ReadAllText(Path.Combine(host.Dir, "access.json")));
        Assert.Contains(alice.Identity.Key, host.Notifier.AccessChanged);
    }

    [Fact]
    public async Task ClearRequests_DropsEveryPendingRequest_AndKeepsDenials()
    {
        var admin = new TestIdentity();
        await using var host = await TestHost.StartAsync([admin]);
        var x = await host.AsAsync(new TestIdentity());
        var y = await host.AsAsync(new TestIdentity());
        var denied = await host.AsAsync(new TestIdentity());
        var boss = await host.AsAsync(admin);
        await denied.AskAsync(Hiking);
        await boss.DenyAsync(denied.Identity.Key);
        await x.AskAsync(Hiking, label: "x");
        await y.AskAsync(Hiking, label: "y");
        host.Notifier.AccessChanged.Clear();

        var cleared = await (await boss.PostAsync(ServicesRoutes.AccessAdminClearRequests)).Content.ReadFromJsonAsync<CountResponse>(ServicesJson.Options);
        Assert.Equal(2, cleared!.Count);
        Assert.Empty((await boss.OverviewAsync()).Requests);
        Assert.Equal(0, host.Notifier.AdminChanged.Last());
        Assert.Equal(new[] { x.Identity.Key, y.Identity.Key }.Order(), host.Notifier.AccessChanged.Order()); // told, so they can ask again
        Assert.Null((await x.MeAsync()).Request);
        Assert.Equal(AccessRequestStates.Denied, (await denied.MeAsync()).Request!.State);
    }

    [Fact]
    public async Task AdminOps_AreForbiddenForApprovedAndAnonymous_AndUnauthorizedWithoutAToken()
    {
        var admin = new TestIdentity();
        await using var host = await TestHost.StartAsync([admin]);
        var boss = await host.AsAsync(admin);
        var alice = await host.AsAsync(new TestIdentity());
        await alice.AskAsync(Hiking);
        await boss.ApproveAsync(alice.Identity.Key);
        var anon = await host.AsAsync(new TestIdentity());

        foreach (var who in new[] { alice, anon })
        {
            Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await who.GetAsync(ServicesRoutes.AccessAdmin)));
            Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await who.ApproveAsync(anon.Identity.Key)));
            Assert.Equal((403, ServicesErrors.Forbidden), await TestHost.ErrorOf(await who.PostAsync(ServicesRoutes.AccessAdminClearRequests)));
        }
        Assert.Equal((401, ServicesErrors.NotProven), await TestHost.ErrorOf(await host.Client.GetAsync(ServicesRoutes.AccessAdmin)));
        Assert.Equal((401, ServicesErrors.NotProven), await TestHost.ErrorOf(await host.Client.GetAsync(ServicesRoutes.AccessMe)));
    }

    [Fact]
    public async Task ApprovalSurvivesARestart_ThroughAccessJson()
    {
        var admin = new TestIdentity();
        var alice = new TestIdentity();
        var dir = Directory.CreateTempSubdirectory("access-restart-").FullName;
        try
        {
            await using (var host = await TestHost.StartAsync([admin], dir: dir))
            {
                var user = await host.AsAsync(alice);
                await user.AskAsync(Hiking, label: "Alice");
                await (await host.AsAsync(admin)).ApproveAsync(alice.Key);
            }
            Assert.True(File.Exists(Path.Combine(dir, "access.json")));

            await using var again = await TestHost.StartAsync([admin], dir: dir);
            Assert.Equal(ServicesAccess.Approved, (await (await again.AsAsync(alice)).MeAsync()).Access);
        }
        finally { Directory.Delete(dir, true); }
    }
}
