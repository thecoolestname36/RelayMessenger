using System.Net;
using System.Net.Sockets;
using System.Text;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Relay.UnitTests;

/// <summary>
/// An MQTT 5 client written byte by byte, for what MQTTnet's own client never sends (DUP, bad UTF-8, topic aliases, half a
/// packet) or never does (stop reading). Without a login it is an unproven web session.
/// </summary>
internal sealed class RawMqttClient : IDisposable
{
    private readonly TcpClient _tcp = new();
    private NetworkStream _stream = null!;

    public byte[] Connack { get; private set; } = [];

    /// <summary>The CONNACK's reason code (0 = accepted).</summary>
    public byte ConnackReason => Connack[1];

    public static async Task<RawMqttClient> ConnectAsync(int port, string clientId, string? user = null, string? password = null, bool cleanStart = true, bool readsSlowly = false)
    {
        var client = new RawMqttClient();
        if (readsSlowly) client._tcp.ReceiveBufferSize = 4096;
        await client._tcp.ConnectAsync(IPAddress.Loopback, port);
        client._stream = client._tcp.GetStream();
        var body = new List<byte>();
        Text(body, "MQTT"u8.ToArray());
        body.Add(5);
        body.Add((byte)((cleanStart ? 0x02 : 0) | (user is null ? 0 : 0xC0)));
        body.AddRange([0, 60]); // keep alive
        var properties = new List<byte>();
        if (user is null) { properties.Add(0x15); Text(properties, Encoding.UTF8.GetBytes(RelayProtocol.AuthMethod)); }
        body.AddRange(VarInt(properties.Count)); body.AddRange(properties);
        Text(body, Encoding.UTF8.GetBytes(clientId));
        if (user is not null) { Text(body, Encoding.UTF8.GetBytes(user)); Text(body, Encoding.UTF8.GetBytes(password!)); }
        await client.SendAsync(0x10, body);
        (_, client.Connack) = await client.ReadAsync();
        return client;
    }

    public Task PublishAsync(string topic, byte[] payload, byte qos = 0, bool dup = false, byte[]? properties = null)
    {
        var body = new List<byte>();
        Text(body, Encoding.UTF8.GetBytes(topic));
        if (qos > 0) body.AddRange([0, 7]); // packet identifier
        body.AddRange(VarInt(properties?.Length ?? 0)); body.AddRange(properties ?? []);
        body.AddRange(payload);
        return SendAsync((byte)(0x30 | (dup ? 8 : 0) | (qos << 1)), body);
    }

    public async Task SubscribeAsync(string filter, byte qos = 0)
    {
        var body = new List<byte> { 0, 9, 0 };
        Text(body, Encoding.UTF8.GetBytes(filter));
        body.Add(qos);
        await SendAsync(0x82, body);
        await ReadAsync();
    }

    /// <summary>One packet: its first byte and its body. Throws when the relay closed the connection.</summary>
    public async Task<(byte Header, byte[] Body)> ReadAsync(int timeoutMs = 15_000)
    {
        using var timeout = new CancellationTokenSource(timeoutMs);
        var one = new byte[1];
        await _stream.ReadExactlyAsync(one, timeout.Token);
        var header = one[0];
        int length = 0, factor = 1;
        do { await _stream.ReadExactlyAsync(one, timeout.Token); length += (one[0] & 127) * factor; factor *= 128; } while ((one[0] & 128) != 0);
        var body = new byte[length];
        await _stream.ReadExactlyAsync(body, timeout.Token);
        return (header, body);
    }

    /// <summary>Whether the relay ends the connection (whatever it still sends is read and dropped).</summary>
    public async Task<bool> IsClosedWithinAsync(int timeoutMs)
    {
        using var timeout = new CancellationTokenSource(timeoutMs);
        var buffer = new byte[4096];
        try { while (await _stream.ReadAsync(buffer, timeout.Token) > 0) { } return true; }
        catch (OperationCanceledException) { return false; }
        catch (IOException) { return true; }
    }

    public Task SendRawAsync(byte[] bytes) => _stream.WriteAsync(bytes).AsTask();

    private Task SendAsync(byte header, List<byte> body) => SendRawAsync([header, .. VarInt(body.Count), .. body]);

    /// <summary>A length-prefixed MQTT 5 string property.</summary>
    public static byte[] StringProperty(byte id, byte[] value) { var p = new List<byte> { id }; Text(p, value); return p.ToArray(); }

    public static byte[] VarInt(int n)
    {
        var bytes = new List<byte>();
        do { var b = (byte)(n % 128); n /= 128; bytes.Add(n > 0 ? (byte)(b | 0x80) : b); } while (n > 0);
        return bytes.ToArray();
    }

    private static void Text(List<byte> to, byte[] value) { to.Add((byte)(value.Length >> 8)); to.Add((byte)value.Length); to.AddRange(value); }

    public void Dispose() => _tcp.Dispose();
}
