using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RelayMessenger.Server.Services.Common.Membership;
using RelayMessenger.Server.Services.Push.Services;

namespace RelayMessenger.Server.Services.Push.UnitTests;

public sealed class ModuleTests
{
    /// <summary>The module's own types all resolve, and it registers the ingest handler with its filters and the membership rule.</summary>
    [Fact]
    public async Task TheModule_ResolvesItsServices()
    {
        await using var host = await PushHost.StartAsync();
        Assert.Equal(["msh/US/2/e/#", "web/1/dm/text/#", "web/1/ch/text/#"], host.Handler.TopicFilters);
        _ = host.Get<ISubscriptionService>();
        _ = host.Get<IMembership>();
        _ = host.Get<IWebPushClient>();
        Assert.NotNull(host.Get<Vapid>().PublicKey);
    }

    /// <summary>With <c>Push:Enabled</c> false nothing is registered: no service, no option, no controller part, no file.</summary>
    [Fact]
    public void WithPushDisabled_NothingIsRegistered()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Push:Enabled"] = "false" }).Build();
        var services = new ServiceCollection();
        services.AddPushModule(configuration);
        Assert.Empty(services);
        Assert.Empty(new ServiceCollection().AddPushModule(new ConfigurationBuilder().Build()));
    }

    /// <summary>Radio safety: nothing in the module publishes to the broker.</summary>
    [Fact]
    public void ThePushModule_NeverReferencesAMqttClient()
    {
        var references = typeof(PushModule).Assembly.GetReferencedAssemblies().Select(a => a.Name);
        Assert.DoesNotContain("MQTTnet", references);
    }
}
