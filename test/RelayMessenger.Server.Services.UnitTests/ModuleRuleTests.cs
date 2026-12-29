using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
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
            Assert.DoesNotContain("RelayMessenger.Server.RelayBroker", Ours(assembly));
    }

    private static readonly Assembly[] ServerAssemblies =
    [
        typeof(Program).Assembly, typeof(ServicesCommonExtensions).Assembly, typeof(AccessModule).Assembly, typeof(HistoryModule).Assembly,
        typeof(PushModule).Assembly, typeof(History.Storage.IHistoryRepository).Assembly, typeof(Store.Program).Assembly, typeof(RelayBroker.Broker.RelayGuards).Assembly,
    ];

    /// <summary>
    /// No key on any server (docs/no-server-keys-plan.md §1): no assembly of the relay, Services or the store refers to the web app's channel
    /// signer or its keys of a Direct channel, <c>WebMessage.Open</c>/<c>Seal</c> (also with a channel's key), Meshtastic's PKI or an AES-CTR, AES-CCM or AES-GCM engine. The one exception is Push's Web Push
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

    /// <summary>The guard can fail: this test assembly seals and opens Direct messages and Direct channels' texts and <c>Shared</c> holds their cipher; the scan names both.</summary>
    [Fact]
    public void TheMessageCipherScan_FindsTheCipherAndTheCallsWhereTheyAre()
    {
        var own = MessageCipherScan.Findings(typeof(ModuleRuleTests).Assembly);
        Assert.Contains("RelayMessenger.Client.Services.Mesh.ChannelSigner", own); // linked into this assembly: found by definition
        Assert.Contains("RelayMessenger.Client.Services.Mesh.ChannelSigningKey", own);
        Assert.Contains("WebMessage.Open", own);
        Assert.Contains("WebMessage.Seal", own);
        Assert.Contains("RelayMessenger.Client.Services.Mesh.DirectChannelKeys", own);
        Assert.Contains("RelayMessenger.Client.Services.Mesh.DirectChannelKey", own);
        Assert.Contains("WebMessage.OpenForChannel", own);
        Assert.Contains("WebMessage.SealForChannel", own);
        Assert.Contains(MessageCipherScan.Findings(typeof(ServicesRoutes).Assembly), f => f.EndsWith(".CcmBlockCipher", StringComparison.Ordinal));
    }

    // ---- No stored history (docs/conversation-modes-plan.md §7) ----

    /// <summary>The host and every assembly of ours it can load, so a new one is checked without being listed.</summary>
    private static Assembly[] ServicesAssemblies()
    {
        List<Assembly> found = [typeof(Program).Assembly];
        for (var i = 0; i < found.Count; i++)
            found.AddRange(Ours(found[i]).Select(name => Assembly.Load(name)).Where(a => !found.Contains(a)).ToArray());
        return [.. found];
    }

    /// <summary>
    /// What in this assembly holds stored history, or can: a type that implements <c>IHistoryRepository</c> other than the store's
    /// caller, and the store's own memory repository, defined or referred to.
    /// </summary>
    private static string[] HistoryHolders(Assembly assembly)
    {
        const string contract = "IHistoryRepository";
        using var file = File.OpenRead(assembly.Location);
        using var pe = new PEReader(file);
        var metadata = pe.GetMetadataReader();
        string NameOf(EntityHandle handle) => handle.Kind switch
        {
            HandleKind.TypeReference => metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)handle).Name),
            HandleKind.TypeDefinition => metadata.GetString(metadata.GetTypeDefinition((TypeDefinitionHandle)handle).Name),
            _ => "",
        };
        var holders = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition)
            .Where(type => type.GetInterfaceImplementations().Any(i => NameOf(metadata.GetInterfaceImplementation(i).Interface) == contract))
            .Select(type => metadata.GetString(type.Name))
            .Where(name => name != "RemoteHistoryRepository");
        var memory = metadata.TypeReferences.Select(h => metadata.GetString(metadata.GetTypeReference(h).Name))
            .Concat(metadata.TypeDefinitions.Select(h => metadata.GetString(metadata.GetTypeDefinition(h).Name)))
            .Where(name => name == "MemoryHistoryRepository");
        return [.. holders.Concat(memory).Distinct()];
    }

    /// <summary>Relay Services stores no history at all: what it takes from the mesh goes to the store, and comes back only in an answer.</summary>
    [Fact]
    public void NoServicesAssembly_HoldsStoredHistory()
    {
        var assemblies = ServicesAssemblies();
        Assert.Contains(typeof(History.Storage.IHistoryRepository).Assembly, assemblies); // the walk reaches the library both processes share
        Assert.DoesNotContain(typeof(Store.Program).Assembly, assemblies);
        foreach (var assembly in assemblies) Assert.Empty(HistoryHolders(assembly));

        Assert.Equal(["MemoryHistoryRepository"], HistoryHolders(typeof(Store.Program).Assembly)); // the guard can fail
    }
}
