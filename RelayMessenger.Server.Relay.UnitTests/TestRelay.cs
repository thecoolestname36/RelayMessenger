using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Adapter;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using MQTTnet.Server;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using RelayMessenger.Server.Relay.Broker;
using RelayMessenger.Server.Relay.Settings;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Relay.UnitTests;

// Self-contained test support for the relay, linked into Services.UnitTests, which runs the relay in process too
// (an in-process MQTT broker wired exactly like Program.cs, on free ports, with a radio login and one service account).

/// <summary>An X25519 identity like the one every web client has. Its node number is its key's.</summary>
internal sealed record TestIdentity(byte[] PrivateKey, byte[] PublicKey)
{
    public static TestIdentity Create()
    {
        var generator = new X25519KeyPairGenerator();
        generator.Init(new X25519KeyGenerationParameters(new SecureRandom()));
        while (true)
        {
            var pair = generator.GenerateKeyPair();
            var identity = new TestIdentity(((X25519PrivateKeyParameters)pair.Private).GetEncoded(), ((X25519PublicKeyParameters)pair.Public).GetEncoded());
            if (MeshNodeNumber.IsUsable(identity.Node)) return identity;
        }
    }

    /// <summary>The node number, as the relay and the web client derive it from the public key.</summary>
    public uint Node => MeshNodeNumber.FromPublicKey(PublicKey);

    public string PublicKeyBase64 => Convert.ToBase64String(PublicKey);

    /// <summary>The same private key claiming someone else's public key: it cannot answer the challenge, so it is unproven.</summary>
    public TestIdentity Impersonating(TestIdentity other) => this with { PublicKey = other.PublicKey };
}

/// <summary>Hand-encoded <c>ServiceEnvelope</c>s with the plain fields the relay reads (channel name and hash, from, to, id).</summary>
internal static class TestEnvelope
{
    public static byte[] Build(uint from, uint id, string channelId = "LongFast", byte channelHash = 8, uint to = 0xFFFFFFFF)
    {
        var packet = new List<byte>();
        packet.Add(0x0D); packet.AddRange(Fixed32(from));              // from = 1
        packet.Add(0x15); packet.AddRange(Fixed32(to));                // to = 2
        packet.Add(0x18); packet.AddRange(Varint(channelHash));        // channel = 3
        packet.Add(0x2A); packet.Add(4); packet.AddRange(new byte[4]); // encrypted = 5
        packet.Add(0x35); packet.AddRange(Fixed32(id));                // id = 6

        var env = new List<byte> { 0x0A };                             // packet = 1
        env.AddRange(Varint((uint)packet.Count));
        env.AddRange(packet);
        var name = Encoding.UTF8.GetBytes(channelId);
        env.Add(0x12); env.AddRange(Varint((uint)name.Length)); env.AddRange(name); // channel_id = 2
        env.Add(0x1A); env.Add(5); env.AddRange("!gate"u8.ToArray());               // gateway_id = 3
        return env.ToArray();
    }

    private static byte[] Fixed32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }

    private static byte[] Varint(uint v)
    {
        var l = new List<byte>();
        while (v >= 0x80) { l.Add((byte)(v | 0x80)); v >>= 7; }
        l.Add((byte)v);
        return l.ToArray();
    }
}

/// <summary>A message a test client received, with every user property the relay (or a publisher) put on it.</summary>
internal sealed record Received(string Topic, byte[] Payload, MqttQualityOfServiceLevel Qos, IReadOnlyList<(string Name, string Value)> Props)
{
    /// <summary>The value of the property, or null; throws when it is there more than once.</summary>
    public string? Get(string name) => Props.Where(p => p.Name == name).Select(p => p.Value).SingleOrDefault();

    public IReadOnlyList<string> All(string name) => Props.Where(p => p.Name == name).Select(p => p.Value).ToArray();

    public string? Source => Get(RelayProperties.Source);
    public string? Key => Get(RelayProperties.Key);
    public string? RelayTime => Get(RelayProperties.Time);
}

/// <summary>A test client (web, radio or service) that records everything the relay sends it, in order.</summary>
internal sealed class Probe
{
    public IMqttClient Client = null!;
    public TestIdentity? Identity;
    public MqttClientConnectResult Ack = null!;
    public readonly List<Received> Log = new();

    public Received[] Snapshot() { lock (Log) return Log.ToArray(); }
    public Received[] Mesh() => Snapshot().Where(r => r.Topic.StartsWith("msh/", StringComparison.Ordinal)).ToArray();

    /// <summary>When false, QoS 1 messages are not acknowledged on receipt: they wait until <see cref="AckAsync"/>.</summary>
    public volatile bool AutoAck = true;
    private readonly List<MqttApplicationMessageReceivedEventArgs> _unacked = new();

    public async Task<int> AckAsync(int count = int.MaxValue)
    {
        MqttApplicationMessageReceivedEventArgs[] batch;
        lock (_unacked)
        {
            batch = _unacked.Take(count).ToArray();
            _unacked.RemoveRange(0, batch.Length);
        }
        foreach (var e in batch) await e.AcknowledgeAsync(CancellationToken.None);
        return batch.Length;
    }

    public void Record(MqttApplicationMessageReceivedEventArgs e)
    {
        if (!AutoAck && e.ApplicationMessage.QualityOfServiceLevel > MqttQualityOfServiceLevel.AtMostOnce)
        {
            e.AutoAcknowledge = false;
            lock (_unacked) _unacked.Add(e);
        }
        var props = (e.ApplicationMessage.UserProperties ?? []).Select(p => (p.Name, p.ReadValueAsString())).ToArray();
        lock (Log) Log.Add(new Received(e.ApplicationMessage.Topic, System.Buffers.BuffersExtensions.ToArray(e.ApplicationMessage.Payload), e.ApplicationMessage.QualityOfServiceLevel, props));
    }

    public Task SubscribeAsync(string filter = "msh/#", MqttQualityOfServiceLevel qos = MqttQualityOfServiceLevel.AtMostOnce)
        => Client.SubscribeAsync(new MqttTopicFilterBuilder().WithTopic(filter).WithQualityOfServiceLevel(qos).Build());

    public async Task WaitForMeshAsync(int count)
    {
        for (var i = 0; i < 500 && Mesh().Length < count; i++) await Task.Delay(20);
        Assert.True(Mesh().Length >= count, $"expected {count} mesh messages, got {Mesh().Length}");
    }
}

/// <summary>A manual clock for <see cref="RelayClock"/>.</summary>
internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan t) => _now += t;
}

/// <summary>Collects log lines, to assert what the relay says.</summary>
internal sealed class CapturingLogger : ILogger
{
    public readonly List<(LogLevel Level, string Text)> Lines = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    { lock (Lines) Lines.Add((logLevel, formatter(state, exception))); }
    public (LogLevel Level, string Text)[] Snapshot() { lock (Lines) return Lines.ToArray(); }
}

/// <summary>
/// A real MQTT broker on a free loopback port with the relay's guards attached exactly as <c>Program.cs</c> does, a radio
/// login (<see cref="DeviceUser"/>) and one service account (<see cref="ServiceUser"/>). The broker has one TCP listener:
/// with <c>asDevicePort</c> it is the radio port (every connection must log in); otherwise it stands in for the
/// <c>/msh</c> WebSocket endpoint (our auth method, or a login forwarded by the phone app). It is a relay alone unless it is given
/// an <c>approval</c>, as a relay that has Relay Services registered.
/// </summary>
internal sealed class TestRelay : IAsyncDisposable
{
    public const string Region = "msh/US/2/e/";
    public const string DeviceUser = "relay";
    public const string DevicePassword = "messenger";
    public const string ServiceUser = "services";
    public const string ServicePassword = "svc-secret";

    public static string TopicOf(string channel = "LongFast") => $"{Region}{channel}/!gate";

    public MqttServer Server = null!;
    public int Port;
    public bool AsDevicePort;
    public ManualTime Time = new(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
    public RelayClock Clock = null!;
    public CapturingLogger Log = new();

    public static RelayAuthOptions DefaultAuth() => new()
    {
        Device = new RelayDeviceAuthOptions { Username = DeviceUser, Password = DevicePassword },
        Services = [new ServiceAccountOptions { Username = ServiceUser, Password = ServicePassword }],
    };

    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        return port;
    }

    public static async Task<TestRelay> StartAsync(bool asDevicePort = false, RelayAuthOptions? auth = null, RateLimitOptions? limits = null, int maxPendingMessagesPerClient = 2_000,
        IBroadcastApproval? approval = null)
    {
        var relay = new TestRelay { Port = FreePort(), AsDevicePort = asDevicePort };
        relay.Clock = new RelayClock(relay.Time);
        relay.Server = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(relay.Port)
            .WithDefaultCommunicationTimeout(RelayGuards.ClientTimeout).WithMaxPendingMessagesPerClient(maxPendingMessagesPerClient).Build());
        // The publish limit is off unless a test asks.
        RelayGuards.Attach(relay.Server, new PublishRateLimiter(Options.Create(limits ?? new RateLimitOptions { Enabled = false })),
            auth ?? DefaultAuth(), relay.Clock, asDevicePort ? relay.Port : -1, relay.Log, approval);
        await relay.Server.StartAsync();
        return relay;
    }

    private static IMqttClient NewClient(Probe probe, Action<IMqttClient>? beforeConnect)
    {
        var client = new MqttClientFactory().CreateMqttClient();
        client.ApplicationMessageReceivedAsync += e => { probe.Record(e); return Task.CompletedTask; };
        beforeConnect?.Invoke(client);
        return client;
    }

    /// <summary>Our web client: MQTT 5, auth method, identity check, no username (<see cref="RelayAuthHandler"/>, the code the real client runs).</summary>
    public async Task<Probe> WebAsync(TestIdentity? identity = null, IEnumerable<(string Name, string Value)>? userProperties = null, Action<IMqttClient>? beforeConnect = null)
    {
        var probe = new Probe { Identity = identity ?? TestIdentity.Create() };
        var builder = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", Port).WithProtocolVersion(MqttProtocolVersion.V500).WithCleanSession(true);
        RelayAuthHandler.Apply(builder, probe.Identity.PrivateKey, probe.Identity.PublicKey, "web-" + Guid.NewGuid().ToString("N"));
        foreach (var (name, value) in userProperties ?? []) builder.WithUserProperty(name, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(value));
        probe.Client = NewClient(probe, beforeConnect);
        probe.Ack = await probe.Client.ConnectAsync(builder.Build());
        return probe;
    }

    /// <summary>A radio (or the phone app forwarding one): username and password, no auth method.</summary>
    public Task<Probe> RadioAsync(string user = DeviceUser, string password = DevicePassword, MqttProtocolVersion version = MqttProtocolVersion.V311, Action<IMqttClient>? beforeConnect = null)
        => LoginAsync(user, password, version, beforeConnect);

    /// <summary>A service account (the default one unless given): username and password, MQTT 5 so it sees the CONNACK properties.</summary>
    public Task<Probe> ServiceAsync(string user = ServiceUser, string password = ServicePassword, MqttProtocolVersion version = MqttProtocolVersion.V500, Action<IMqttClient>? beforeConnect = null)
        => LoginAsync(user, password, version, beforeConnect);

    private async Task<Probe> LoginAsync(string user, string password, MqttProtocolVersion version, Action<IMqttClient>? beforeConnect)
    {
        var probe = new Probe();
        var options = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", Port).WithProtocolVersion(version).WithCleanSession(true).WithCredentials(user, password).Build();
        probe.Client = NewClient(probe, beforeConnect);
        probe.Ack = await probe.Client.ConnectAsync(options);
        return probe;
    }

    /// <summary>Connects and returns the reason the relay refused with (MQTTnet returns the code for MQTT 5 and throws, code only in the text, for 3.1.1).</summary>
    public static async Task<MqttClientConnectResultCode> RefusedWith(Func<Task<MqttClientConnectResult>> connect)
    {
        try
        {
            var code = (await connect()).ResultCode;
            Assert.NotEqual(MqttClientConnectResultCode.Success, code);
            return code;
        }
        catch (MqttConnectingFailedException ex)
        {
            var text = ex.ToString();
            return Enum.GetValues<MqttClientConnectResultCode>().Where(c => c != MqttClientConnectResultCode.Success).OrderByDescending(c => c.ToString().Length)
                .First(c => text.Contains(c.ToString(), StringComparison.Ordinal));
        }
    }

    public static Task<MqttClientConnectResultCode> RefusedWith(Func<Task<Probe>> connect)
        => RefusedWith(async () => (await connect()).Ack);

    /// <summary>A CONNACK user property, or null.</summary>
    public static string? Property(MqttClientConnectResult ack, string name)
        => ack.UserProperties?.FirstOrDefault(p => p.Name == name)?.ReadValueAsString();

    /// <summary>Publishes a packet the way a web client does (QoS 1, acknowledged after the relay handled it).</summary>
    public async Task<MqttClientPublishResult> PublishAsync(Probe from, uint node, uint id, string channel = "LongFast", byte hash = 8)
    {
        Time.Advance(TimeSpan.FromMinutes(1));
        return await from.Client.PublishBinaryAsync(TopicOf(channel), TestEnvelope.Build(node, id, channel, hash), MqttQualityOfServiceLevel.AtLeastOnce);
    }

    private uint _sentinel = 0xEEEE; // a new packet each time: a web client's exact repeat is not passed on

    /// <summary>
    /// Proves that nothing else is on its way to <paramref name="probes"/>: a live packet on another channel goes to all of
    /// them, and a session's messages arrive in order, so anything the relay sent earlier would show up before it. Each call waits for
    /// its own packet: one a probe has from an earlier call proves nothing about what came since.
    /// </summary>
    public async Task SentinelAsync(Probe sender, params Probe[] probes)
    {
        var sentinel = TestEnvelope.Build(0xEEEE, Interlocked.Increment(ref _sentinel), "Sentinel", 1);
        await sender.Client.PublishBinaryAsync(TopicOf("Sentinel"), sentinel, MqttQualityOfServiceLevel.AtLeastOnce);
        foreach (var p in probes)
        {
            for (var i = 0; i < 250 && !p.Mesh().Any(m => m.Payload.SequenceEqual(sentinel)); i++) await Task.Delay(20);
            Assert.Contains(p.Mesh(), m => m.Payload.SequenceEqual(sentinel));
        }
    }

    /// <summary>
    /// Connects with a raw MQTT 3.1.1 CONNECT that carries a Will message (topic <paramref name="willTopic"/>, payload
    /// <paramref name="willPayload"/>), reads the CONNACK and drops the connection without a DISCONNECT, so the broker
    /// publishes the Will. Returns the CONNACK return code (0 = accepted).
    /// </summary>
    public async Task<int> ConnectWithWillAndDropAsync(string user, string password, string willTopic, byte[] willPayload)
    {
        static void Str(List<byte> l, byte[] b) { l.Add((byte)(b.Length >> 8)); l.Add((byte)b.Length); l.AddRange(b); }
        var body = new List<byte>();
        Str(body, "MQTT"u8.ToArray()); body.Add(4);
        body.Add(0xC6);                      // username, password, will, clean session
        body.Add(0); body.Add(60);           // keep alive
        Str(body, Encoding.UTF8.GetBytes("will-" + Guid.NewGuid().ToString("N")));
        Str(body, Encoding.UTF8.GetBytes(willTopic));
        Str(body, willPayload);
        Str(body, Encoding.UTF8.GetBytes(user));
        Str(body, Encoding.UTF8.GetBytes(password));
        var packet = new List<byte> { 0x10 };
        var remaining = body.Count;
        do { var b = (byte)(remaining % 128); remaining /= 128; packet.Add(remaining > 0 ? (byte)(b | 0x80) : b); } while (remaining > 0);
        packet.AddRange(body);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, Port);
        var stream = tcp.GetStream();
        await stream.WriteAsync(packet.ToArray());
        var ack = new byte[4];
        var read = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (read < 4) { var n = await stream.ReadAsync(ack.AsMemory(read), timeout.Token); if (n == 0) break; read += n; }
        return read == 4 ? ack[3] : -1;
    } // disposing the socket ends the connection without a DISCONNECT

    /// <summary>
    /// A raw MQTT 3.1.1 client that logs in, subscribes to <c>msh/#</c> and then never reads from its socket, so the broker's
    /// queue for it fills up. Dispose it to end the connection.
    /// </summary>
    public async Task<TcpClient> ConnectNonReadingSubscriberAsync(string user, string password)
    {
        static void Str(List<byte> l, byte[] b) { l.Add((byte)(b.Length >> 8)); l.Add((byte)b.Length); l.AddRange(b); }
        var body = new List<byte>();
        Str(body, "MQTT"u8.ToArray()); body.Add(4);
        body.Add(0xC2);                      // username, password, clean session
        body.Add(0); body.Add(60);
        Str(body, Encoding.UTF8.GetBytes("stalled-" + Guid.NewGuid().ToString("N")));
        Str(body, Encoding.UTF8.GetBytes(user));
        Str(body, Encoding.UTF8.GetBytes(password));
        var connect = new List<byte> { 0x10, (byte)body.Count };
        connect.AddRange(body);
        var subscribe = new List<byte> { 0x82, 0, 0, 1 };
        Str(subscribe, "msh/#"u8.ToArray()); subscribe.Add(0);
        subscribe[1] = (byte)(subscribe.Count - 2);

        var tcp = new TcpClient { ReceiveBufferSize = 4096 };
        await tcp.ConnectAsync(IPAddress.Loopback, Port);
        var stream = tcp.GetStream();
        await stream.WriteAsync(connect.ToArray());
        var ack = new byte[4];
        await stream.ReadExactlyAsync(ack); // CONNACK
        await stream.WriteAsync(subscribe.ToArray());
        await stream.ReadExactlyAsync(new byte[5]); // SUBACK; nothing is read after this
        return tcp;
    }

    /// <summary>Waits until no client is connected.</summary>
    public async Task WaitUntilNoClientsAsync()
    {
        for (var i = 0; i < 250 && (await Server.GetClientsAsync()).Count > 0; i++) await Task.Delay(20);
    }

    public async ValueTask DisposeAsync() => await Server.StopAsync();
}
