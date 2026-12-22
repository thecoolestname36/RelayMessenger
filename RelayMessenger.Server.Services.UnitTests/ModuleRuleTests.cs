using System.Reflection;
using RelayMessenger.Server.Services.Access;
using RelayMessenger.Server.Services.Common;
using RelayMessenger.Server.Services.History;
using RelayMessenger.Server.Services.Push;
using RelayMessenger.Shared.Services;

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

    private static readonly Assembly[] ServerAssemblies =
    [
        typeof(Program).Assembly, typeof(ServicesCommonExtensions).Assembly, typeof(AccessModule).Assembly, typeof(HistoryModule).Assembly,
        typeof(PushModule).Assembly, typeof(History.Storage.IHistoryRepository).Assembly, typeof(Store.Program).Assembly, typeof(Relay.Broker.RelayGuards).Assembly,
    ];

    /// <summary>
    /// No key on any server (docs/no-server-keys-plan.md §1): no assembly of the relay, Services or the store refers to the web app's channel
    /// signer, <c>WebMessage.Open</c>/<c>Seal</c>, Meshtastic's PKI or an AES-CTR, AES-CCM or AES-GCM engine. The one exception is Push's Web Push
    /// encryption (RFC 8291), which uses .NET's <c>AesGcm</c> in Push alone.
    /// </summary>
    [Fact]
    public void NoServerAssembly_OpensAMessage()
    {
        foreach (var assembly in ServerAssemblies) Assert.Empty(MessageCipherScan.Findings(assembly));

        // The exception is real (so it cannot linger after Push stops using it) and it is the only one.
        Assert.Equal(["System.Security.Cryptography.AesGcm"], MessageCipherScan.Findings(typeof(PushModule).Assembly, withExceptions: false));
        Assert.Equal([("RelayMessenger.Server.Services.Push", "System.Security.Cryptography.AesGcm")], MessageCipherScan.Allowed);
    }

    /// <summary>The guard can fail: this test assembly seals and opens Direct messages and <c>Shared</c> holds their cipher; the scan names both.</summary>
    [Fact]
    public void TheMessageCipherScan_FindsTheCipherAndTheCallsWhereTheyAre()
    {
        var own = MessageCipherScan.Findings(typeof(ModuleRuleTests).Assembly);
        Assert.Contains("RelayMessenger.Client.Services.Mesh.ChannelSigner", own); // linked into this assembly: found by definition
        Assert.Contains("RelayMessenger.Client.Services.Mesh.ChannelSigningKey", own);
        Assert.Contains("WebMessage.Open", own);
        Assert.Contains("WebMessage.Seal", own);
        Assert.Contains(MessageCipherScan.Findings(typeof(ServicesRoutes).Assembly), f => f.EndsWith(".CcmBlockCipher", StringComparison.Ordinal));
    }
}
