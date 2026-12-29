using System.Buffers.Binary;
using System.Text;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>Hand-encoded ServiceEnvelopes with the plain fields History reads (channel name and hash, from, to, id, encrypted or decoded).</summary>
internal static class TestEnvelope
{
    public const string Region = "US";

    public static string ChannelTopic(string name) => $"msh/{Region}/2/e/{name}/!gate";

    public const string DirectTopic = $"msh/{Region}/2/e/PKI/!gate";

    /// <summary>A channel packet (<paramref name="decoded"/> false = the radio's <c>encrypted</c> form, true = a gateway's plaintext).</summary>
    public static byte[] Channel(uint from, uint id, string name, byte hash, bool decoded = false)
        => Build(from, id, name, hash, 0xFFFFFFFF, decoded);

    /// <summary>A PKI direct message from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static byte[] Direct(uint from, uint to, uint id) => Build(from, id, "PKI", 0, to, decoded: false);

    private static byte[] Build(uint from, uint id, string channelId, byte channelHash, uint to, bool decoded)
    {
        var packet = new List<byte>();
        packet.Add(0x0D); packet.AddRange(Fixed32(from));              // from = 1
        packet.Add(0x15); packet.AddRange(Fixed32(to));                // to = 2
        packet.Add(0x18); packet.AddRange(Varint(channelHash));        // channel = 3
        packet.Add(decoded ? (byte)0x22 : (byte)0x2A); packet.Add(4); packet.AddRange(new byte[4]); // decoded = 4, encrypted = 5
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
