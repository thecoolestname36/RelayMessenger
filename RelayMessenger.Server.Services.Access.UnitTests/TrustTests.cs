using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Access.Options;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>Trust, node binding and the Access options. People are not approved: a key is an admin's, or it is not.</summary>
public class TrustTests
{
    [Fact]
    public async Task OnlyAnAdminOfTheSettings_IsTrusted_AndHasItsNodeBound()
    {
        var admin = new TestIdentity();
        await using var host = await TestHost.StartAsync([admin]);
        var trust = host.Services.GetRequiredService<ITrustedUsers>();
        var alice = await host.AsAsync();
        await alice.AskAsync(ApprovalKinds.History, [alice.With(admin)]);
        await (await host.AsAsync(admin)).ApproveAsync(ApprovalKinds.History, alice.With(admin).Id);

        // An approval is the conversation's: it makes nobody more than they were.
        Assert.Equal(TrustLevel.None, await trust.GetTrustAsync(alice.Identity.Key));
        Assert.Null(await trust.GetBoundKeyAsync(alice.Identity.Node));
        Assert.Equal(ServicesAccess.Anonymous, (await alice.MeAsync()).Access);

        Assert.Equal(TrustLevel.Admin, await trust.GetTrustAsync(admin.Key));
        Assert.Equal(admin.Key, await trust.GetBoundKeyAsync(admin.Node));
        Assert.Equal(new AccessMeResponse(ServicesAccess.Admin), await (await host.AsAsync(admin)).MeAsync());
        Assert.Equal((401, ServicesErrors.NotProven), await TestHost.ErrorOf(await host.Client.GetAsync(ServicesRoutes.AccessMe)));
    }

    [Fact]
    public async Task SecondKeyForAnAdminsNode_IsRefused()
    {
        var intruder = new TestIdentity();
        // An admin's key that has the intruder's node: what a brute-forced crc32 collision would give.
        await using var bound = await TestHost.StartAsync(settings: new() { ["Access:AdminKeys:0"] = intruder.CollidingKey() });

        var challenge = (await bound.Client.GetFromJsonAsync<ChallengeResponse>(ServicesRoutes.AuthChallenge, ServicesJson.Options))!;
        var refused = await bound.Client.PostAsJsonAsync(ServicesRoutes.AuthToken,
            new TokenRequest(intruder.Key, challenge.Id, intruder.Answer(challenge.Challenge, challenge.Id)), ServicesJson.Options);
        Assert.Equal((403, ServicesErrors.NodeBound), await TestHost.ErrorOf(refused));

        // Where no admin has that node, the same key logs in.
        await using var host = await TestHost.StartAsync([new TestIdentity()]);
        Assert.NotEmpty(await host.LoginAsync(intruder));
    }

    [Fact]
    public void TheOptions_AreTheAdmins_TheRelaysKey_AndTheRequestCap()
        => Assert.Equal(["AdminKeys", "MaxApprovalRequests", "RelayKey"], typeof(AccessOptions).GetProperties().Select(p => p.Name).Order());

    [Fact]
    public void TheOptionsValidator_RefusesABadKeyAndACapBelowOne_WithoutEchoingTheValue()
    {
        var validator = new AccessOptionsValidator();
        Assert.True(validator.Validate(null, new AccessOptions()).Succeeded);
        Assert.True(validator.Validate(null, new AccessOptions { AdminKeys = [new TestIdentity().Key], RelayKey = "a-shared-key", MaxApprovalRequests = 1 }).Succeeded);
        var bad = validator.Validate(null, new AccessOptions { AdminKeys = ["secret-private-key", ""], RelayKey = "secret key", MaxApprovalRequests = 0 });
        Assert.True(bad.Failed);
        Assert.Equal(4, bad.Failures!.Count());
        Assert.DoesNotContain(bad.Failures!, f => f.Contains("secret"));
    }

    [Fact]
    public async Task AMalformedAdminKey_StopsTheHostAtStartUp()
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => TestHost.StartAsync(settings: new() { ["Access:AdminKeys:0"] = "junk" }));
        Assert.Contains("Access:AdminKeys[0]", ex.ToString());
    }

    [Fact]
    public async Task TheOptionsComeFromTheAccessSection_AndTheDefaultCapIsTheContracts()
    {
        var admin = new TestIdentity();
        await using var host = await TestHost.StartAsync([admin], maxRequests: 7);
        var options = host.Services.GetRequiredService<IOptions<AccessOptions>>().Value;
        Assert.Equal([admin.Key], options.AdminKeys);
        Assert.Equal(7, options.MaxApprovalRequests);
        Assert.Equal(TestHost.RelayKey, options.RelayKey);
        Assert.Equal((100, ""), (new AccessOptions().MaxApprovalRequests, new AccessOptions().RelayKey));
    }
}
