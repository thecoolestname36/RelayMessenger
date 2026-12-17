using Microsoft.Extensions.DependencyInjection;
using RelayMessenger.Server.Services.Common.Access;
using RelayMessenger.Server.Services.Push.Services;

namespace RelayMessenger.Server.Services.Push.UnitTests;

public sealed class ModuleTests
{
    /// <summary>The module's own types all resolve, and it registers the Access subscriber, the ingest handler and its filters.</summary>
    [Fact]
    public async Task TheModule_ResolvesItsServices()
    {
        await using var host = await PushHost.StartAsync();
        Assert.IsType<PushAccessSubscriber>(Assert.Single(host.Get<IEnumerable<IAccessSubscriber>>()));
        Assert.Equal(["msh/US/2/e/#", "web/1/text/#"], host.Handler.TopicFilters);
        _ = host.Get<IPushLeaseService>();
        _ = host.Get<ISubscriptionService>();
        _ = host.Get<IWebPushClient>();
        Assert.NotNull(host.Get<Vapid>().PublicKey);
    }

    /// <summary>Radio safety: nothing in the module publishes to the broker.</summary>
    [Fact]
    public void ThePushModule_NeverReferencesAMqttClient()
    {
        var references = typeof(PushModule).Assembly.GetReferencedAssemblies().Select(a => a.Name);
        Assert.DoesNotContain("MQTTnet", references);
    }
}
