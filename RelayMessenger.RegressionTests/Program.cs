using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Meshtastic.Crypto;
using Meshtastic.Protobufs;
using MQTTnet;
using RelayMessenger.Shared;

// The regression run's tool: a fake Meshtastic radio on a LOCAL test relay's radio port, and key generation.
// See REGRESSION.md for the checklist and AGENTS.md for how to run it.
//
//   keygen <dir>                                        writes <dir>/admin.key (private, base64) and <dir>/admin.pub
//   key <seed>                                          prints "<public key base64> !<crc32 node>" for a seeded radio key
//   nodeinfo <from> <seed> <name>                       NodeInfo on LongFast (default key) announcing the seed's key
//   text <from> <seed> <text>                           channel text on LongFast
//   dm <from> <seed> <toHex> <toPublicKeyBase64> <text> PKI direct message sealed with the seed's key
//   position <from> <seed> <lat> <lon>                  a position (decimal degrees) on LongFast
//   neighbors <from> <seed> <nodeHex:snr>...            Neighbor Info: the nodes this radio hears, each with its SNR (dB)
//
// Options (anywhere after the command): --precision <bits> sets the position's precision bits (the map's privacy
// circle); --channel <name>:<pskBase64> sends nodeinfo / text / position on that channel
// instead of LongFast with the default key ("AQ=="); --short <name> sets the NodeInfo short name (default: the first
// four characters of the long name).
//
// <from> is a node number in hex (an "old", pre-2.8 number) or "canon" for crc32(public key), as firmware 2.8 numbers
// nodes. A seed always gives the same key, so runs are repeatable. The radio login comes from RADIO_USER / RADIO_PASS,
// else from the relay's appsettings.Development.json (RelayAuth:Device). RADIO_HOST (default 127.0.0.1:1883) must be a
// loopback address: this tool must never publish to a real relay, whose gateway radios would put the packets on the air.

if (args.Length == 0) return Usage();
var options = new Dictionary<string, string>();
{
    var rest = new List<string>();
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i] is "--channel" or "--short" or "--precision" && i + 1 < args.Length) options[args[i][2..]] = args[++i];
        else rest.Add(args[i]);
    }
    args = rest.ToArray();
}
try
{
    switch (args[0])
    {
        case "keygen": return KeyGen(args);
        case "key":
            {
                var (_, pub) = SeededKey(Arg(args, 1));
                Console.WriteLine($"{Convert.ToBase64String(pub)} {Hex(MeshNodeNumber.FromPublicKey(pub))}");
                return 0;
            }
        case "nodeinfo" or "text" or "dm" or "position" or "neighbors": return await PublishAsync(args, options);
        default: return Usage();
    }
}
catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or IOException)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}

static int Usage()
{
    Console.Error.WriteLine("usage: keygen <dir> | key <seed> | nodeinfo <from> <seed> <name> | text <from> <seed> <text> | dm <from> <seed> <toHex> <toPublicKeyBase64> <text> | position <from> <seed> <lat> <lon> | neighbors <from> <seed> <nodeHex:snr>...  [--precision <bits>] [--channel <name>:<pskBase64>] [--short <name>]");
    return 2;
}

static string Arg(string[] args, int i) => args.Length > i ? args[i] : throw new ArgumentException($"Missing argument {i}.");

static string Hex(uint node) => $"!{node:x8}";

static (byte[] Private, byte[] Public) SeededKey(string seed)
{
    var priv = SHA256.HashData(Encoding.UTF8.GetBytes("relaymessenger-regression-radio-" + seed));
    return (priv, PKIEncryption.GetPublicKeyFromPrivateKey(priv));
}

static Data NeighborsData(string[] args, uint from)
{
    var info = new NeighborInfo { NodeId = from, NodeBroadcastIntervalSecs = 900 };
    foreach (var spec in args.Skip(3))
    {
        var parts = spec.Split(':');
        info.Neighbors.Add(new Neighbor { NodeId = Convert.ToUInt32(parts[0].TrimStart('!'), 16), Snr = float.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) });
    }
    return new Data { Portnum = PortNum.NeighborinfoApp, Bitfield = 1, Payload = info.ToByteString() };
}

static int KeyGen(string[] args)
{
    var dir = Arg(args, 1);
    Directory.CreateDirectory(dir);
    var priv = PKIEncryption.GeneratePrivateKey();
    var pub = PKIEncryption.GetPublicKeyFromPrivateKey(priv);
    File.WriteAllText(Path.Combine(dir, "admin.key"), Convert.ToBase64String(priv));
    File.WriteAllText(Path.Combine(dir, "admin.pub"), Convert.ToBase64String(pub));
    Console.WriteLine($"{Convert.ToBase64String(pub)} {Hex(MeshNodeNumber.FromPublicKey(pub))}");
    return 0;
}

static async Task<int> PublishAsync(string[] args, Dictionary<string, string> options)
{
    var mode = args[0];
    var (priv, pub) = SeededKey(Arg(args, 2));
    var from = Arg(args, 1) == "canon" ? MeshNodeNumber.FromPublicKey(pub) : Convert.ToUInt32(Arg(args, 1).TrimStart('!'), 16);
    if (!MeshNodeNumber.IsUsable(from)) throw new ArgumentException("Not a usable node number.");
    var id = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
    MeshPacket packet;
    string channelId;
    if (mode == "dm")
    {
        var to = Convert.ToUInt32(Arg(args, 3).TrimStart('!'), 16);
        var data = new Data { Portnum = PortNum.TextMessageApp, Payload = ByteString.CopyFromUtf8(Arg(args, 5)), Bitfield = 1 };
        packet = new MeshPacket
        {
            From = from, To = to, Id = id, HopLimit = 3, HopStart = 3, PkiEncrypted = true, PublicKey = ByteString.CopyFrom(pub),
            Encrypted = ByteString.CopyFrom(PKIEncryption.Encrypt(priv, Convert.FromBase64String(Arg(args, 4)), data.ToByteArray(), id, from)),
        };
        channelId = "PKI";
    }
    else
    {
        var data = mode switch
        {
            "nodeinfo" => new Data
            {
                Portnum = PortNum.NodeinfoApp, Bitfield = 1,
                Payload = new User
                {
                    Id = Hex(from), LongName = Arg(args, 3),
                    ShortName = options.TryGetValue("short", out var shortName) ? shortName : Arg(args, 3)[..Math.Min(4, Arg(args, 3).Length)],
                    HwModel = HardwareModel.HeltecV3, PublicKey = ByteString.CopyFrom(pub),
                }.ToByteString(),
            },
            "position" => new Data
            {
                Portnum = PortNum.PositionApp, Bitfield = 1,
                Payload = new Position
                {
                    LatitudeI = (int)Math.Round(double.Parse(Arg(args, 3), System.Globalization.CultureInfo.InvariantCulture) * 1e7),
                    LongitudeI = (int)Math.Round(double.Parse(Arg(args, 4), System.Globalization.CultureInfo.InvariantCulture) * 1e7),
                    Time = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    PrecisionBits = options.TryGetValue("precision", out var bits) ? uint.Parse(bits) : 0,
                }.ToByteString(),
            },
            "neighbors" => NeighborsData(args, from),
            _ => new Data { Portnum = PortNum.TextMessageApp, Bitfield = 1, Payload = ByteString.CopyFromUtf8(Arg(args, 3)) },
        };
        var (channelName, key) = Channel(options);
        byte hash = 0;
        foreach (var b in Encoding.UTF8.GetBytes(channelName)) hash ^= b;
        foreach (var b in key) hash ^= b;
        packet = new MeshPacket
        {
            From = from, To = 0xFFFFFFFF, Channel = hash, Id = id, HopLimit = 3, HopStart = 3,
            RxTime = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Encrypted = ByteString.CopyFrom(AesCtr(key, data.ToByteArray(), id, from)),
        };
        channelId = channelName;
    }

    var (host, port) = RadioEndpoint();
    var (user, pass) = RadioLogin();
    var envelope = new ServiceEnvelope { Packet = packet, ChannelId = channelId, GatewayId = Hex(from) };
    using var client = new MqttClientFactory().CreateMqttClient();
    await client.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer(host, port).WithCredentials(user, pass)
        .WithClientId("regression-radio-" + Guid.NewGuid().ToString("N")[..8]).Build());
    await client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic($"msh/US/2/e/{channelId}/{Hex(from)}").WithPayload(envelope.ToByteArray()).Build());
    await client.DisconnectAsync();
    Console.WriteLine($"{mode} from {Hex(from)} (key {Hex(MeshNodeNumber.FromPublicKey(pub))}) id {id}");
    return 0;
}

// The channel to send on (--channel <name>:<pskBase64>, default LongFast "AQ=="), with its PSK expanded as Meshtastic
// does: one byte N selects the default key with its last byte bumped by N-1; 16 or 32 bytes are used as they are.
static (string Name, byte[] Key) Channel(Dictionary<string, string> options)
{
    var text = options.TryGetValue("channel", out var c) ? c : "LongFast:AQ==";
    var colon = text.LastIndexOf(':');
    if (colon <= 0) throw new ArgumentException("--channel is <name>:<pskBase64>.");
    var psk = Convert.FromBase64String(text[(colon + 1)..]);
    var key = Convert.FromHexString("d4f1bb3a20290759f0bcffabcf4e6901"); // the default key
    if (psk.Length == 1) key[^1] = (byte)(key[^1] + psk[0] - 1);
    else if (psk.Length is 16 or 32) key = psk;
    else throw new ArgumentException("This tool takes a one-byte, 16-byte or 32-byte PSK (no unencrypted channels).");
    return (text[..colon], key);
}

// Meshtastic channel encryption: AES-CTR, nonce = packet id (u64 LE) | from (u32 LE) | 0.
static byte[] AesCtr(byte[] key, byte[] plain, uint id, uint from)
{
    var counter = new byte[16];
    BitConverter.GetBytes((ulong)id).CopyTo(counter, 0);
    BitConverter.GetBytes(from).CopyTo(counter, 8);
    using var aes = Aes.Create();
    aes.Key = key;
    var output = new byte[plain.Length];
    for (var i = 0; i < plain.Length; i += 16)
    {
        var stream = aes.EncryptEcb(counter, PaddingMode.None);
        for (var j = 0; j < 16 && i + j < plain.Length; j++) output[i + j] = (byte)(plain[i + j] ^ stream[j]);
        for (var k = 15; k >= 12 && ++counter[k] == 0; k--) { }
    }
    return output;
}

static (string Host, int Port) RadioEndpoint()
{
    var text = Environment.GetEnvironmentVariable("RADIO_HOST") ?? "127.0.0.1:1883";
    var parts = text.Split(':');
    var host = parts[0];
    var port = parts.Length > 1 ? int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : 1883;
    var loopback = host == "localhost" || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
    if (!loopback) throw new InvalidOperationException($"RADIO_HOST {host} is not a loopback address: the fake radio only talks to a local test relay.");
    return (host, port);
}

static (string User, string Pass) RadioLogin()
{
    var user = Environment.GetEnvironmentVariable("RADIO_USER");
    var pass = Environment.GetEnvironmentVariable("RADIO_PASS");
    if (!string.IsNullOrEmpty(user) && !string.IsNullOrEmpty(pass)) return (user, pass);
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RelayMessenger.sln"))) dir = dir.Parent;
    if (dir is null) throw new InvalidOperationException("Set RADIO_USER and RADIO_PASS (repository root not found).");
    var path = Path.Combine(dir.FullName, "RelayMessenger.Server", "appsettings.Development.json");
    using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
    var device = doc.RootElement.GetProperty("RelayAuth").GetProperty("Device");
    return (device.GetProperty("Username").GetString()!, device.GetProperty("Password").GetString()!);
}
