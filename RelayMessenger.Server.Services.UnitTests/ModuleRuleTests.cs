using System.Reflection;
using RelayMessenger.Server.Services.Access;
using RelayMessenger.Server.Services.Common;
using RelayMessenger.Server.Services.History;
using RelayMessenger.Server.Services.Push;

namespace RelayMessenger.Server.Services.UnitTests;

/// <summary>
/// docs/relay-services-plan.md §2: a module references <c>Common</c> and <c>Shared</c> only, never another module or the
/// host (History also its storage library, which the store process runs too); <c>Common</c> references <c>Shared</c> only; nothing in Services references the relay.
/// </summary>
public class ModuleRuleTests
{
    public static TheoryData<string> Modules => new() { typeof(AccessModule).Assembly.Location, typeof(HistoryModule).Assembly.Location, typeof(PushModule).Assembly.Location };

    private static string[] Ours(Assembly assembly)
        => assembly.GetReferencedAssemblies().Select(a => a.Name!).Where(n => n.StartsWith("RelayMessenger.", StringComparison.Ordinal)).ToArray();

    [Theory]
    [MemberData(nameof(Modules))]
    public void AModule_ReferencesOnlyCommonAndShared(string location)
    {
        var assembly = Assembly.LoadFrom(location);
        List<string> allowed = ["RelayMessenger.Server.Services.Common", "RelayMessenger.Shared"];
        if (assembly == typeof(HistoryModule).Assembly) allowed.Add("RelayMessenger.Server.Services.History.Storage");
        Assert.All(Ours(assembly), name => Assert.Contains(name, allowed));
        Assert.Contains("RelayMessenger.Server.Services.Common", Ours(assembly)); // the check sees real references
    }

    [Fact]
    public void Common_ReferencesOnlyShared()
        => Assert.All(Ours(typeof(ServicesCommonExtensions).Assembly), name => Assert.Equal("RelayMessenger.Shared", name));

    [Fact]
    public void NothingInServices_ReferencesTheRelay()
    {
        foreach (var assembly in new[] { typeof(Program).Assembly, typeof(ServicesCommonExtensions).Assembly, typeof(AccessModule).Assembly,
                     typeof(HistoryModule).Assembly, typeof(PushModule).Assembly })
            Assert.DoesNotContain("RelayMessenger.Server.Relay", Ours(assembly));
    }
}
