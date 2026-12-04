using System.Text;
using MQTTnet;
using MQTTnet.Adapter;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using RelayMessenger.Shared;
using Xunit;
using RelayMessenger.Server.Settings;

namespace RelayMessenger.Server.UnitTests;

/// <summary>An X25519 identity like the one every web client has (Settings, Security). Its node number is its key's.</summary>
public sealed record TestIdentity(byte[] PrivateKey, byte[] PublicKey)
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

    /// <summary>The same private key claiming someone else's public key: it cannot answer the challenge, so it is anonymous.</summary>
    public TestIdentity Impersonating(TestIdentity other) => this with { PublicKey = other.PublicKey };
}

/// <summary>
/// Connects MQTTnet clients to an in-process relay the way the real ones do: <see cref="ConnectWebAsync"/> is our web
/// client (MQTT 5, auth method, identity check, no username); <see cref="ConnectRadioAsync"/> is a radio (username and
/// password, no auth method). Which rules apply is decided by the relay's transport classification: the in-process
/// broker has one TCP listener, which tests make the radio port (device port = its port) or the stand-in for the
/// WebSocket endpoint (device port = -1).
/// </summary>
public static class TestRelayClients
{
    public static async Task<(IMqttClient Client, MqttClientConnectResult Ack)> ConnectWebAsync(int port, TestIdentity? identity = null,
        IEnumerable<(string Name, string Value)>? userProperties = null, string? clientId = null, Action<IMqttClient>? beforeConnect = null)
    {
        identity ??= TestIdentity.Create();
        var builder = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithProtocolVersion(MqttProtocolVersion.V500).WithCleanSession(true);
        RelayAuthHandler.Apply(builder, identity.PrivateKey, identity.PublicKey, clientId ?? "web-" + Guid.NewGuid().ToString("N"));
        foreach (var (name, value) in userProperties ?? []) builder.WithUserProperty(name, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(value));
        var client = new MqttClientFactory().CreateMqttClient();
        beforeConnect?.Invoke(client);
        var ack = await client.ConnectAsync(builder.Build());
        return (client, ack);
    }

    public static async Task<(IMqttClient Client, MqttClientConnectResult Ack)> ConnectRadioAsync(int port, string user = "relay", string password = "messenger",
        MqttProtocolVersion version = MqttProtocolVersion.V311, IEnumerable<(string Name, string Value)>? userProperties = null, Action<IMqttClient>? beforeConnect = null)
    {
        var builder = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithProtocolVersion(version).WithCleanSession(true).WithCredentials(user, password);
        if (version == MqttProtocolVersion.V500)
            foreach (var (name, value) in userProperties ?? []) builder.WithUserProperty(name, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(value));
        var client = new MqttClientFactory().CreateMqttClient();
        beforeConnect?.Invoke(client);
        var ack = await client.ConnectAsync(builder.Build());
        return (client, ack);
    }

    /// <summary>Connects and returns the reason the relay refused with. MQTTnet 5 returns the code for MQTT 5 and throws (code only in the text) for 3.1.1.</summary>
    public static async Task<MqttClientConnectResultCode> RefusedWith(Func<Task<MqttClientConnectResult>> connect)
    {
        try
        {
            var ack = await connect();
            Assert.NotEqual(MqttClientConnectResultCode.Success, ack.ResultCode);
            return ack.ResultCode;
        }
        catch (MqttConnectingFailedException ex)
        {
            var text = ex.ToString();
            return Enum.GetValues<MqttClientConnectResultCode>().Where(c => c != MqttClientConnectResultCode.Success).OrderByDescending(c => c.ToString().Length)
                .First(c => text.Contains(c.ToString(), StringComparison.Ordinal));
        }
    }

    public static Task<MqttClientConnectResultCode> RefusedWith(Func<Task<(IMqttClient Client, MqttClientConnectResult Ack)>> connect)
        => RefusedWith(async () => (await connect()).Ack);

    /// <summary>A CONNACK user property, or null.</summary>
    public static string? Property(MqttClientConnectResult ack, string name)
        => ack.UserProperties?.FirstOrDefault(p => p.Name == name)?.ReadValueAsString();

    /// <summary>The relay settings the tests use for the radio login: <c>relay</c> / <c>messenger</c>.</summary>
    public static RelayAuthOptions DeviceAuth { get; } = new() { Device = new RelayDeviceAuthOptions { Username = "relay", Password = "messenger" } };
}
