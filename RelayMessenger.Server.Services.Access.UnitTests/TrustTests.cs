using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Access.Options;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>Trust, node binding and the Access options.</summary>
public class TrustTests
{
    private static readonly string Hiking = KeyedConversationId.ForChannel("Hiking", new byte[16]).ToString();

    [Fact]
    public async Task TrustFollowsApproval()
    {
        var admin = new TestIdentity();
        await using var host = await TestHost.StartAsync([admin]);
        var trust = host.Services.GetRequiredService<ITrustedUsers>();
        var alice = await host.AsAsync(new TestIdentity());
        var boss = await host.AsAsync(admin);

        Assert.Equal(TrustLevel.None, await trust.GetTrustAsync(alice.Identity.Key));
        Assert.Equal(TrustLevel.Admin, await trust.GetTrustAsync(admin.Key));
        Assert.Null(await trust.GetBoundKeyAsync(alice.Identity.Node));
        Assert.Equal(admin.Key, await trust.GetBoundKeyAsync(admin.Node));

        await alice.AskAsync(Hiking);
        await boss.ApproveAsync(alice.Identity.Key);
        Assert.Equal(TrustLevel.Approved, await trust.GetTrustAsync(alice.Identity.Key));
        Assert.Equal(alice.Identity.Key, await trust.GetBoundKeyAsync(alice.Identity.Node));
        Assert.Equal(HttpStatusCode.OK, (await alice.GetAsync("/test/approved")).StatusCode);

        await boss.RevokeAsync(alice.Identity.Key);
        Assert.Equal(TrustLevel.None, await trust.GetTrustAsync(alice.Identity.Key));
        Assert.Null(await trust.GetBoundKeyAsync(alice.Identity.Node));
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.GetAsync("/test/approved")).StatusCode);
    }

    [Fact]
    public async Task SecondKeyForATrustedNode_IsRefused()
    {
        var admin = new TestIdentity();
        await using var host = await TestHost.StartAsync([admin]);
        var intruder = new TestIdentity();
        // A trusted key (an admin) that has the intruder's node: what a brute-forced crc32 collision would give.
        var colliding = intruder.CollidingKey();
        await using var bound = await TestHost.StartAsync(configure: b => b.Configuration.AddInMemoryCollectionSafe("Access:AdminKeys:0", colliding));

        var challenge = (await bound.Client.GetFromJsonAsync<ChallengeResponse>(ServicesRoutes.AuthChallenge, ServicesJson.Options))!;
        var refused = await bound.Client.PostAsJsonAsync(ServicesRoutes.AuthToken,
            new TokenRequest(intruder.Key, challenge.Id, intruder.Answer(challenge.Challenge, challenge.Id)), ServicesJson.Options);
        Assert.Equal((403, ServicesErrors.NodeBound), await TestHost.ErrorOf(refused));

        // Anybody else, and the trusted key's own node, still log in.
        Assert.NotEmpty(await host.LoginAsync(intruder));
    }

    [Fact]
    public async Task Approval_RefusesACollidingNode()
    {
        var admin = new TestIdentity();
        var asker = new TestIdentity();
        var dir = Directory.CreateTempSubdirectory("access-collide2-").FullName;
        try
        {
            await using var host = await TestHost.StartAsync([admin], dir: dir);
            var boss = await host.AsAsync(admin);
            var user = await host.AsAsync(asker);
            await user.AskAsync(Hiking, label: "Mallory");

            // Another key with the asker's node becomes trusted behind the pending request (a second admin key, say).
            var repo = host.Services.GetRequiredService<RelayMessenger.Server.Services.Access.Storage.IAccessRepository>();
            await repo.AddApprovedAsync(new RelayMessenger.Server.Services.Access.Storage.ApprovedUser(asker.CollidingKey(), "Alice", "!00000001", 1));

            var request = Assert.Single((await boss.OverviewAsync()).Requests);
            Assert.True(request.NodeCollides); // the admin's list flags it
            Assert.Equal((409, ServicesErrors.NodeBound), await TestHost.ErrorOf(await boss.ApproveAsync(asker.Key)));
            Assert.Equal(ServicesAccess.Anonymous, (await user.MeAsync()).Access);
            Assert.Single((await boss.OverviewAsync()).Requests); // still pending: the admin may deny it
            Assert.Empty(host.Subscriber.Approved);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ThereIsNoAutoApprove_TheOptionsAreAdminKeysAndTheRequestCapOnly()
        => Assert.Equal(["AdminKeys", "MaxAccessRequests"], typeof(AccessOptions).GetProperties().Select(p => p.Name).Order());

    [Fact]
    public void TheOptionsValidator_RefusesABadAdminKeyAndACapBelowOne_WithoutEchoingTheValue()
    {
        var validator = new AccessOptionsValidator();
        Assert.True(validator.Validate(null, new AccessOptions { AdminKeys = [new TestIdentity().Key] }).Succeeded);
        var bad = validator.Validate(null, new AccessOptions { AdminKeys = ["secret-private-key", ""], MaxAccessRequests = 0 });
        Assert.True(bad.Failed);
        Assert.Equal(3, bad.Failures!.Count());
        Assert.DoesNotContain(bad.Failures!, f => f.Contains("secret-private-key"));
    }

    [Fact]
    public async Task AMalformedAdminKey_StopsTheHostAtStartUp()
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => TestHost.StartAsync(configure: b => b.Configuration.AddInMemoryCollectionSafe("Access:AdminKeys:0", "junk")));
        Assert.Contains("Access:AdminKeys[0]", ex.ToString());
    }

    [Fact]
    public async Task TheAdminKeysAndTheCapComeFromTheAccessSection()
    {
        var admin = new TestIdentity();
        await using var host = await TestHost.StartAsync([admin], maxRequests: 7);
        var options = host.Services.GetRequiredService<IOptions<AccessOptions>>().Value;
        Assert.Equal([admin.Key], options.AdminKeys);
        Assert.Equal(7, options.MaxAccessRequests);
        Assert.Equal(ServicesAccess.Admin, (await (await host.AsAsync(admin)).MeAsync()).Access);
    }
}

internal static class ConfigurationTestExtensions
{
    public static void AddInMemoryCollectionSafe(this Microsoft.Extensions.Configuration.IConfigurationBuilder builder, string key, string value)
        => Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(builder, new Dictionary<string, string?> { [key] = value });
}
