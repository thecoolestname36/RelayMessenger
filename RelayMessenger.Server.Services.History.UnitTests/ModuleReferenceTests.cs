namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>docs/relay-services-plan.md §2: a module references Common and Shared only (History also its storage library, which the store process runs too); the relay Shared only.</summary>
public class ModuleReferenceTests
{
    [Fact]
    public void ReferencesOnlyAllowedProjects()
    {
        string[] allowed = ["RelayMessenger.Server.Services.Common", "RelayMessenger.Server.Services.History.Storage", "RelayMessenger.Shared"];
        var ours = typeof(RelayMessenger.Server.Services.History.HistoryModule).Assembly.GetReferencedAssemblies()
            .Select(a => a.Name!)
            .Where(n => n.StartsWith("RelayMessenger.", StringComparison.Ordinal));
        Assert.All(ours, name => Assert.Contains(name, allowed));
    }
}
