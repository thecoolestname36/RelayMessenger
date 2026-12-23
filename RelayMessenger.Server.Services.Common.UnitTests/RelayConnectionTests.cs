using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet.Formatter;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.UnitTests;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.UnitTests;

/// <summary>A module's relay connection against an in-process broker (from the push POC's <c>RelayConnectionTests</c>).</summary>
public class RelayConnectionTests
{
    private const string Filter = "msh/US/2/e/#";

    private static RelayAccountOptions Account => new() { Username = TestBroker.User, Password = TestBroker.Password };

    private static RelayConnection Connection(string url, RecordingHandler handler, TimeSpan? ping = null, RelayConnectionRegistry? registry = null,
        TimeProvider? time = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
        => new("test", new Uri(url), Account, handler, ping, NullLogger.Instance, registry, time, delay);

    [Fact]
    public async Task LogsInAsTheServiceAccount_SubscribesTheHandlersFilters_AlsoAfterAReconnect_AndNeverPublishes()
    {
        await using var broker = await TestBroker.StartAsync();
        var handler = new RecordingHandler(Filter, "msh/US/2/json/#");
        using var connection = Connection(broker.Url, handler);
        await connection.StartAsync(default);
        await Wait.UntilAsync(() => broker.Subscriptions.Count >= 2 && connection.IsConnected, "the subscription");

        var connect = Assert.Single(broker.Connects);
        Assert.Matches("^relay-test-[0-9a-f]{8}$", connect.ClientId);
        Assert.Equal((TestBroker.User, TestBroker.Password), (connect.UserName, connect.Password));
        Assert.True(string.IsNullOrEmpty(connect.AuthMethod)); // never relay-x25519
        Assert.Equal(30, connect.KeepAlive);
        Assert.Equal([Filter, "msh/US/2/json/#"], broker.Subscriptions.Select(s => s.Filter));
        Assert.Equal(1_700_000_000_000, Assert.Single(handler.Connected).ServerTimeMs);

        await broker.DisconnectAsync(connect.ClientId);
        await Wait.UntilAsync(() => broker.Subscriptions.Count >= 4 && connection.IsConnected, "the subscription after the reconnect");
        Assert.Equal([Filter, "msh/US/2/json/#", Filter, "msh/US/2/json/#"], broker.Subscriptions.Select(s => s.Filter));
        Assert.Equal(2, handler.Connected.Count);
        Assert.Empty(broker.Publishes); // the service only subscribes
        await connection.StopAsync(default);
    }

    [Fact]
    public async Task APacket_ReachesTheHandler_WithTopicPayloadAndTheRelaysUserProperties_OneAtATime()
    {
        await using var broker = await TestBroker.StartAsync();
        var handler = new RecordingHandler(Filter);
        using var connection = Connection(broker.Url, handler);
        await connection.StartAsync(default);
        await Wait.UntilAsync(() => connection.IsConnected, "the connection");

        const string topic = "msh/US/2/e/Hiking/!0a0b0c0d";
        for (var i = 0; i < 5; i++)
            await broker.InjectAsync(topic, [1, 2, 3, (byte)i], (RelayProperties.Source, RelayProperties.SourceWebProven), (RelayProperties.Key, "S0VZ"), (RelayProperties.Time, "42"));
        await Wait.UntilAsync(() => handler.Packets.Count == 5, "five packets");

        var packet = handler.Packets.First();
        Assert.Equal(topic, packet.Topic);
        Assert.Equal(new byte[] { 1, 2, 3, 0 }, packet.Payload.ToArray());
        Assert.Equal(RelayProperties.SourceWebProven, packet.Source);
        Assert.Equal("S0VZ", packet.Key);
        Assert.Equal(42, packet.RelayTimeMs);
        Assert.Equal([0, 1, 2, 3, 4], handler.Packets.Select(p => (int)p.Payload.Span[3])); // in order
        Assert.Equal(1, handler.MaxConcurrent);
        await connection.StopAsync(default);
    }

    [Fact]
    public async Task AHandlerThatThrows_SkipsThatPacketOnly()
    {
        await using var broker = await TestBroker.StartAsync();
        var handler = new RecordingHandler(Filter) { ThrowOnPacket = true };
        using var connection = Connection(broker.Url, handler);
        await connection.StartAsync(default);
        await Wait.UntilAsync(() => connection.IsConnected, "the connection");

        await broker.InjectAsync("msh/US/2/e/A/!1", [1]);
        await broker.InjectAsync("msh/US/2/e/A/!1", [2]);
        await Wait.UntilAsync(() => handler.Packets.Count == 1, "the second packet");
        Assert.Equal(2, handler.Packets.Single().Payload.Span[0]);
        Assert.True(connection.IsConnected);
        await connection.StopAsync(default);
    }

    [Fact]
    public async Task WithAPingInterval_ItPingsAndReportsAlive()
    {
        await using var broker = await TestBroker.StartAsync();
        var handler = new RecordingHandler(Filter);
        using var connection = Connection(broker.Url, handler, ping: TimeSpan.FromMilliseconds(100));
        await connection.StartAsync(default);
        await Wait.UntilAsync(() => handler.Alive.Count >= 2, "two pings");
        await connection.StopAsync(default);
    }

    [Fact]
    public async Task WhilePacketsArrive_NoPingCountsAsAlive_OnAQuietLinkItDoesAgain()
    {
        // A ping's answer can overtake packets the relay had ready before it, so it proves nothing while packets arrive.
        await using var broker = await TestBroker.StartAsync();
        var handler = new RecordingHandler(Filter);
        using var connection = Connection(broker.Url, handler, ping: TimeSpan.FromMilliseconds(100));
        connection.PingSettle = TimeSpan.FromMilliseconds(150);
        await connection.StartAsync(default);
        await Wait.UntilAsync(() => connection.IsConnected, "the connection");

        using var stop = new CancellationTokenSource();
        var busy = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested) { await broker.InjectAsync("msh/US/2/e/A/!1", [1]); await Task.Delay(20); }
        });
        await Wait.UntilAsync(() => handler.Packets.Count >= 5, "packets");
        await Task.Delay(400); // a ping that began on the quiet link has ended by now
        var before = handler.Alive.Count;
        await Task.Delay(1000);
        Assert.Equal(before, handler.Alive.Count);

        await stop.CancelAsync();
        await busy;
        await Wait.UntilAsync(() => handler.Alive.Count > before, "a ping on the quiet link");
        await connection.StopAsync(default);
    }

    [Fact]
    public async Task APingCountsFromWhenItWasSent()
    {
        // What the relay sent after the ping left may still be on its way when the answer is in.
        await using var broker = await TestBroker.StartAsync();
        var handler = new RecordingHandler(Filter);
        using var connection = Connection(broker.Url, handler, ping: TimeSpan.FromMilliseconds(100));
        connection.PingSettle = TimeSpan.FromMilliseconds(800);
        await connection.StartAsync(default);
        await Wait.UntilAsync(() => !handler.Alive.IsEmpty, "a ping");

        Assert.True(TimeProvider.System.GetElapsedTime(handler.Alive.First().Timestamp) >= TimeSpan.FromMilliseconds(700));
        await connection.StopAsync(default);
    }

    [Fact]
    public async Task WithoutAPingInterval_NoAliveIsReported()
    {
        await using var broker = await TestBroker.StartAsync();
        var handler = new RecordingHandler(Filter);
        using var connection = Connection(broker.Url, handler);
        await connection.StartAsync(default);
        await Wait.UntilAsync(() => connection.IsConnected, "the connection");
        await Task.Delay(300);
        Assert.Empty(handler.Alive);
        await connection.StopAsync(default);
    }

    [Fact]
    public async Task ARefusedLogin_IsNotConnected_AndRetries()
    {
        await using var broker = await TestBroker.StartAsync();
        var handler = new RecordingHandler(Filter);
        var delays = new ConcurrentQueue<TimeSpan>();
        using var connection = new RelayConnection("test", new Uri(broker.Url), new RelayAccountOptions { Username = "svc", Password = "wrong" }, handler, null,
            NullLogger.Instance, delay: (d, ct) => { delays.Enqueue(d); return Task.Delay(10, ct); });
        await connection.StartAsync(default);
        await Wait.UntilAsync(() => delays.Count >= 3, "three attempts");
        Assert.False(connection.IsConnected);
        Assert.Empty(handler.Connected);
        await connection.StopAsync(default);
    }

    [Fact]
    public async Task ARelayThatNeverAnswers_IsGivenUp_AndTriedAgain()
    {
        // MQTTnet ignores its own time limit once it is given a token: such a connect would hang until the process ends.
        var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        silent.Start();
        var delays = new ConcurrentQueue<TimeSpan>();
        using var connection = Connection($"mqtt://127.0.0.1:{((System.Net.IPEndPoint)silent.LocalEndpoint).Port}", new RecordingHandler(Filter),
            delay: (d, ct) => { delays.Enqueue(d); return Task.Delay(10, ct); });
        connection.ConnectTimeout = TimeSpan.FromMilliseconds(200);
        await connection.StartAsync(default);
        await Wait.UntilAsync(() => delays.Count >= 2, "two attempts");
        await connection.StopAsync(default);
        silent.Stop();
    }

    [Fact]
    public async Task AConnectionThatFailed_IsClosedBeforeTheWait_NotAfterIt()
    {
        await using var broker = await TestBroker.StartAsync();
        var handler = new RecordingHandler(Filter) { ThrowOnConnected = true };
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var connection = Connection(broker.Url, handler, delay: (_, ct) => { waiting.TrySetResult(); return Task.Delay(Timeout.Infinite, ct); });
        await connection.StartAsync(default);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));

        for (var i = 0; i < 100 && (await broker.Server.GetClientsAsync()).Count > 0; i++) await Task.Delay(20);
        Assert.Empty(await broker.Server.GetClientsAsync());
        await connection.StopAsync(default);
    }

    [Fact]
    public async Task BacksOff_FromOneSecondDoublingToThirty()
    {
        var delays = new ConcurrentQueue<TimeSpan>();
        using var connection = Connection("ws://127.0.0.1:1/msh", new RecordingHandler(Filter),
            delay: (delay, ct) =>
            {
                delays.Enqueue(delay);
                return delays.Count < 7 ? Task.CompletedTask : Task.Delay(Timeout.InfiniteTimeSpan, ct);
            });
        await connection.StartAsync(default);
        await Wait.UntilAsync(() => delays.Count >= 7, "seven attempts");
        await connection.StopAsync(default);
        Assert.Equal([1, 2, 4, 8, 16, 30, 30], delays.Select(d => (int)d.TotalSeconds));
    }

    [Fact]
    public async Task TheBackoffStartsAgainAtOneSecond_AfterAConnectionThatWasUp()
    {
        await using var broker = await TestBroker.StartAsync();
        var delays = new ConcurrentQueue<TimeSpan>();
        var handler = new RecordingHandler(Filter);
        using var connection = Connection(broker.Url, handler, delay: (d, ct) => { delays.Enqueue(d); return Task.Delay(10, ct); });
        await connection.StartAsync(default);
        await Wait.UntilAsync(() => connection.IsConnected, "the connection");

        await broker.StopAsync(); // down: attempts fail and back off
        await Wait.UntilAsync(() => delays.Count >= 4, "failed attempts");
        Assert.Equal([1, 2, 4], delays.Take(3).Select(d => (int)d.TotalSeconds)); // the first wait is 1 s again, not left over from before

        await broker.Server.StartAsync();
        await Wait.UntilAsync(() => connection.IsConnected, "the connection again");
        await connection.StopAsync(default);
    }

    [Theory]
    [InlineData("ws://relay.example.com/msh")]
    [InlineData("wss://relay.example.com/msh")]
    [InlineData("mqtt://relay.example.com:1883")]
    public void TheConnection_HasTheServiceAccountAndNoWill(string url)
    {
        using var connection = Connection(url, new RecordingHandler(Filter));
        var options = connection.BuildOptions();
        Assert.Equal((TestBroker.User, TestBroker.Password), (options.Credentials!.GetUserName(options), System.Text.Encoding.UTF8.GetString(options.Credentials.GetPassword(options)!)));
        Assert.Null(options.WillTopic); // a will would be a publish
        Assert.Equal(MqttProtocolVersion.V500, options.ProtocolVersion);
        Assert.True(string.IsNullOrEmpty(options.AuthenticationMethod));
        Assert.Equal(TimeSpan.FromSeconds(30), options.KeepAlivePeriod);
    }

    [Fact]
    public void ReadyFollowsEveryRegisteredConnection()
    {
        var registry = new RelayConnectionRegistry();
        Assert.Empty(registry.Snapshot()); // none registered: ready
        using var connection = Connection("ws://127.0.0.1:1/msh", new RecordingHandler(Filter), registry: registry);
        Assert.Equal([("test", false)], registry.Snapshot()); // registered and down: not ready
    }

    /// <summary>Common's code refers to no publish method or publish message of MQTTnet at all (radio safety).</summary>
    [Fact]
    public void TheAssembly_NeverRefersToAPublish()
    {
        using var file = File.OpenRead(typeof(RelayConnection).Assembly.Location);
        using var pe = new PEReader(file);
        var metadata = pe.GetMetadataReader();
        var members = metadata.MemberReferences.Select(h => metadata.GetString(metadata.GetMemberReference(h).Name)).ToList();
        var types = metadata.TypeReferences.Select(h => metadata.GetString(metadata.GetTypeReference(h).Name)).ToList();
        Assert.Contains("SubscribeAsync", members); // the check sees MQTTnet calls
        Assert.DoesNotContain(members, m => m.Contains("Publish", StringComparison.OrdinalIgnoreCase) || m.Contains("Enqueue") && m.Contains("Message"));
        Assert.DoesNotContain(members, m => m.StartsWith("WithWill", StringComparison.Ordinal));
        Assert.DoesNotContain(types, t => t.Contains("MqttApplicationMessageBuilder") || t.Contains("ManagedMqttClient"));
    }

    /// <summary>
    /// No key on any server (docs/no-server-keys-plan.md §1): the assembly refers to no code that opens or makes a message. The
    /// other server assemblies are checked by the same scan in <c>Services.UnitTests</c>, which can see them.
    /// </summary>
    [Fact]
    public void NoServerAssembly_OpensAMessage()
    {
        Assert.Empty(MessageCipherScan.Findings(typeof(RelayConnection).Assembly));
        Assert.Contains("SubscribeAsync", MemberNames(typeof(RelayConnection).Assembly)); // the scan reads a real assembly's metadata
    }

    /// <summary>The guard can fail: <c>Shared</c> holds <c>WebMessage</c>, the Direct message cipher (AES-CCM), and the scan names it.</summary>
    [Fact]
    public void TheMessageCipherScan_FindsTheCipherWhereOneIs()
    {
        var found = MessageCipherScan.Findings(typeof(ServicesRoutes).Assembly);
        Assert.Contains(found, f => f.EndsWith(".CcmBlockCipher", StringComparison.Ordinal));
        Assert.Contains(found, f => f.EndsWith(".AesEngine", StringComparison.Ordinal));
        // And the keys of a Direct channel, which seal with a channel's key: this test assembly has them linked in.
        Assert.Contains("RelayMessenger.Client.Services.Mesh.DirectChannelKeys", MessageCipherScan.Findings(typeof(RelayConnectionTests).Assembly));
    }

    private static List<string> MemberNames(Assembly assembly)
    {
        using var file = File.OpenRead(assembly.Location);
        using var pe = new PEReader(file);
        var metadata = pe.GetMetadataReader();
        return metadata.MemberReferences.Select(h => metadata.GetString(metadata.GetMemberReference(h).Name)).ToList();
    }
}
