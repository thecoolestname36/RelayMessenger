using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Server.Services.History.Storage.Remote;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Store.UnitTests;

public sealed class StoreTests
{
    private static readonly StoredPacket Packet = new("msh/US/2/e/LongFast/!g", [0, 1, 255], 10, 1, 2, ConversationId.Channel("LongFast", 8), true);

    [Theory]
    [InlineData(null)]
    [InlineData("wrong")]
    [InlineData("secre")]
    [InlineData("secret2")]
    public async Task WithAKey_EveryRouteRefusesACallerWithoutIt(string? given)
    {
        using var store = TestStore.Start("secret");
        using var http = store.Client();
        if (given is not null) http.DefaultRequestHeaders.Authorization = new("Bearer", given);
        foreach (var route in new[] { StoreHistoryRoutes.Packets, StoreHistoryRoutes.Page, StoreHistoryRoutes.Purge, StoreHistoryRoutes.Cursors, StoreHistoryRoutes.Joined, StoreHistoryRoutes.Forget })
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync(route, new { })).StatusCode);
        foreach (var route in new[] { StoreHistoryRoutes.Usage, StoreHistoryRoutes.Newest, "/" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(route)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PutAsJsonAsync(StoreHistoryRoutes.Epoch, new StoreEpochRequest(1))).StatusCode);
        await Assert.ThrowsAsync<StoreUnavailableException>(() => store.Repository(given).AddAsync(Packet));
        Assert.Equal(0, (await store.Repository("secret").GetUsageAsync()).Total);
    }

    [Fact]
    public async Task WithoutAKey_ACallerNeedsNone()
    {
        using var store = TestStore.Start(key: "");
        Assert.True(await store.Repository(null).AddAsync(Packet));
        Assert.False(await store.Repository("not needed").AddAsync(Packet)); // the same packet again
    }

    [Fact]
    public async Task APacket_ComesBackExactlyAsItWasStored()
    {
        using var store = TestStore.Start();
        var dm = Packet with { Bucket = ConversationId.Direct(0xFFFFFFF0, 7), From = 0xFFFFFFF0, Id = uint.MaxValue, RelayTimeMs = 1_797_000_000_123, Proven = false, SenderKey = "c2VuZGVy" };
        var r = store.Repository(null);
        await r.AddAsync(dm);
        var back = Assert.Single((await r.GetPageAsync([new PageSource(dm.Bucket, 0)], null, 10)).Packets);
        Assert.Equal(dm.Payload, back.Payload);
        Assert.Equal(dm, back with { Payload = dm.Payload });
    }

    [Theory]
    [InlineData("/history/packets", "{}")]
    [InlineData("/history/packets", """{"packet":{"topic":"t","payload":"AQ==","bucket":"nonsense"}}""")]
    [InlineData("/history/packets", """{"topic":"t","payload":"AQ==","bucket":"ch:8:LongFast"}""")] // a packet outside its request
    [InlineData("/history/cursors", "{}")]
    [InlineData("/history/cursors", """{"key":"A","moves":[{"bucket":"nonsense","upToMs":100}]}""")]
    [InlineData("/history/cursors", """{"moves":[{"bucket":"ch:8:LongFast","upToMs":100}]}""")]
    [InlineData("/history/joined", "{}")]
    [InlineData("/history/joined", """{"key":"A","buckets":["nonsense"],"nowMs":100}""")]
    [InlineData("/history/joined", """{"buckets":["ch:8:LongFast"],"nowMs":100}""")]
    [InlineData("/history/forget", "{}")]
    [InlineData("/history/forget", """{"bucket":"dc:nonsense"}""")]
    [InlineData("/history/page", "{}")]
    [InlineData("/history/page", """{"sources":[{"bucket":"nonsense"}],"limit":5}""")]
    [InlineData("/history/page", """{"sources":[],"limit":0}""")]
    [InlineData("/history/purge", "{}")] // a body without its fields must not empty the store
    [InlineData("/history/purge", """{"bucket":"nonsense"}""")]
    public async Task AMalformedCall_Is400_AndChangesNothing(string route, string body)
    {
        using var store = TestStore.Start();
        await store.Repository(null).AddAsync(Packet);
        using var http = store.Client();
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync(route, new StringContent(body, Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(1, (await store.Repository(null).GetUsageAsync()).Total);
    }

    [Theory]
    [InlineData("Store:Key", "two words")]
    [InlineData("Store:Key", "é")]
    [InlineData("History:MaxPackets", "0")]
    public void ABadSetting_StopsItAtStartUp(string key, string value)
        => Assert.Throws<InvalidOperationException>(() => TestStore.Build(new() { [key] = value }));

    /// <summary>
    /// The store answers and never asks (docs/approvals-contract.md §5): its code refers to nothing that opens a connection, neither
    /// .NET's nor History's own caller of a store, which is in the library it shares with Relay Services.
    /// </summary>
    [Fact]
    public void TheStore_CallsNoOtherServer()
    {
        Assert.DoesNotContain(TypesReferredToBy(typeof(Program).Assembly), CallsAServer);
        Assert.Contains(TypesReferredToBy(typeof(StoreTests).Assembly), CallsAServer); // these tests do: the check can fail
        Assert.Contains(TypesReferredToBy(typeof(RemoteHistoryRepository).Assembly), CallsAServer);

        static bool CallsAServer(string type) => type is nameof(RemoteHistoryRepository) or "Socket" or "TcpClient" or "UdpClient" or "ClientWebSocket"
            or "WebClient" or "WebRequest" or "HubConnectionBuilder" or "SocketsHttpHandler" or "HttpMessageInvoker"
            || type.Contains("HttpClient", StringComparison.Ordinal);
    }

    private static List<string> TypesReferredToBy(Assembly assembly)
    {
        using var pe = new PEReader(File.OpenRead(assembly.Location));
        var metadata = pe.GetMetadataReader();
        return metadata.TypeReferences.Select(h => metadata.GetString(metadata.GetTypeReference(h).Name)).ToList();
    }

    /// <summary>
    /// Radio safety: the process that holds old packets has no way to reach the relay. Its own code and the storage library do
    /// not refer to MQTTnet at all; Shared does, for the web client's login, but creates no client and sends no message.
    /// </summary>
    [Fact]
    public void RadioSafety_TheStoreCannotConnectToTheRelay()
    {
        Assembly[] own = [typeof(Program).Assembly, typeof(IHistoryRepository).Assembly];
        Assert.All(own, a => Assert.DoesNotContain(a.GetReferencedAssemblies(), n => n.Name!.Contains("MQTT", StringComparison.OrdinalIgnoreCase)));
        Assert.All(own, a => Assert.All(a.GetReferencedAssemblies().Select(n => n.Name!).Where(n => n.StartsWith("RelayMessenger.", StringComparison.Ordinal)),
            n => Assert.Contains(n, new[] { "RelayMessenger.Server.Services.History.Storage", "RelayMessenger.Shared" })));

        foreach (var assembly in own.Append(typeof(ConversationId).Assembly))
        {
            using var pe = new PEReader(File.OpenRead(assembly.Location));
            var metadata = pe.GetMetadataReader();
            var types = metadata.TypeReferences.Select(h => metadata.GetString(metadata.GetTypeReference(h).Name)).ToList();
            Assert.NotEmpty(types);
            Assert.DoesNotContain(types, t => t is "MqttClientFactory" or "MqttFactory" or "IMqttClient" or "MqttClient" or "ClientWebSocket" or "TcpClient" or "Socket"
                || t.Contains("MqttApplicationMessage", StringComparison.Ordinal));
            if (own.Contains(assembly)) Assert.DoesNotContain(types, t => t is "RelayAuthHandler");
        }
    }
}
