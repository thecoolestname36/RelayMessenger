namespace RelayMessenger.Server.RelayBroker.UnitTests;

/// <summary>docs/relay-services-plan.md §2: a module references Common and Shared only; the relay Shared only.</summary>
public class ProjectReferenceTests
{
    [Fact]
    public void ReferencesOnlyAllowedProjects()
    {
        string[] allowed = ["RelayMessenger.Shared"];
        var ours = typeof(RelayMessenger.Server.RelayBroker.Program).Assembly.GetReferencedAssemblies()
            .Select(a => a.Name!)
            .Where(n => n.StartsWith("RelayMessenger.", StringComparison.Ordinal));
        Assert.All(ours, name => Assert.Contains(name, allowed));
    }
}
