using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Meshtastic.Crypto;
using Meshtastic.Protobufs;
using MQTTnet;
using RelayMessenger.RegressionTests;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

// The regression run's tool: a fake Meshtastic radio on a LOCAL test relay's radio port, and key generation.
// See REGRESSION.md for the checklist and AGENTS.md for how to run it.
//
//   keygen <dir>                                        writes <dir>/admin.key (private, base64) and <dir>/admin.pub, and the same for Relay Services' key (services)
//   key <seed>                                          prints "<public key base64> !<crc32 node>" for a seeded radio key
//   nodeinfo <from> <seed> <name>                       NodeInfo on LongFast (default key) announcing the seed's key
//   text <from> <seed> <text>                           channel text on LongFast; --reply <id> answers a message, --emoji makes it a reaction to it (dm too);
//                                                       --to <node>: addressed to one node, still under the channel's key
//   dm <from> <seed> <toHex> <toPublicKeyBase64> <text> PKI direct message sealed with the seed's key; with --await <seconds> it asks for an
//                                                       acknowledgment (want_ack), as radios do, listens that long and prints every one:
//                                                       "ack N of packet N" lines, then "N acks" (exit 3 when none came)
//                                                       --position <lat> <lon> [--precision <bits>]: first a PKI POSITION_APP to the node (no want_ack, no want_response; bits default 32), then the text
//   dmwait <from> <seed> <peerPubKeyBase64> <answers> --await <seconds>
//                                                       a radio that holds the seed's key (--keyfile: a web app's) and answers DMs to it as firmware does, for
//                                                       <seconds>. <answers> is a comma list, one for each DM in turn (the last repeats): ack (a DM it can read:
//                                                       acknowledgment NONE on the channel, want_ack), nokey (PKI_UNKNOWN_PUBKEY on the channel), silent (nothing).
//                                                       Prints "listening ..." when ready, "dm from ... id N want_ack B hop_limit H ..." for each DM, "answered ...",
//                                                       "ack ..." for each acknowledgment of its own answer, "nodeinfo ..." for each NodeInfo sent to it, then
//                                                       "N dms, N acks, N nodeinfos"
//   position <from> <seed> <lat> <lon>                  a position (decimal degrees) on LongFast
//   waypoint <from> <seed> <lat> <lon> <name>           a waypoint on LongFast, any latitude and longitude the wire can hold
//   neighbors <from> <seed> <nodeHex:snr>...            Neighbor Info: the nodes this radio hears, each with its SNR (dB)
//   posreq <from> <seed> <toHex>                        a position request (POSITION_APP, want_response) addressed to one node
//   inforeq <from> <seed> <toHex> <name>                a NodeInfo request (NODEINFO_APP carrying this radio's user, want_response) addressed to one node
//   crowd nodeinfo|dm <prefix> <count> [<toHex> <toPublicKeyBase64>]
//                                                       one packet each from <count> radios (seeds <prefix>1..), on one connection: a NodeInfo
//                                                       on the channel, or (dm) a PKI direct message "<prefix> dm N" to <toHex>; prints "... senders: !a:publicKeyBase64 !b:publicKeyBase64 ..."
//   fill <from> <seed> <count> <text>                   <count> channel texts "<text> N" from one radio, on one connection (a large store)
//   convid <name>:<pskBase64>                           prints the channel's two conversation ids, "dc:{channel id} ch:{hash}:{publicSigningKey}:{name}" (a
//                                                       channel with no key has 64 zeros as its Broadcast side's signing key)
//   webstream --channel <name>:<pskBase64> --side <direct|broadcast> [--starts N] [--keyfile <file>] [--stamp <text>] [--noproof]
//   webstream --dm <peerPublicKeyBase64> [--starts N] [--keyfile <file>]
//   webstream --conv <conversationId> [--starts N] [--keyfile <file>]     (any id as written, no certificate)
//                                                       pages one side of the channel's (with the identity's member certificate; --noproof sends none) or the DM's
//                                                       whole stored history from Relay Services (POST /history/page,
//                                                       SERVICES_URL or SERVICES_PORT, default http://127.0.0.1:5100) N times over as the
//                                                       identity of the key file; prints "paged: N starts, P packets per start" (exit 4 on a refusal).
//                                                       For a channel it syncs first and pages with the stamp the server gives: from now on, or from the
//                                                       stamp it shows. An identity with a key file keeps its stamps beside it (<file>.stamps), so what
//                                                       comes after its first call is served to the later ones. --stamp: shows this one instead
//   weblink <name>:<pskBase64> [--keyfile <file>]       makes a history link as a member's app does: says so in the Direct channel and gets the stamp from
//                                                       Relay Services; prints "stamp <text>", which goes behind "&history=" in the channel's link (exit 3: refused)
//   webask <what> <conversation> --keyfile <file> [--number N]
//                                                       asks for one service (<what>: broadcast, notifications or history) for one conversation as the identity
//                                                       in the key file; an admin's own request (run/admin.key) is approved at once, which is how a channel is
//                                                       approved in advance. <conversation>: channel:<name>:<pskBase64> (empty psk = no key; both sides, each
//                                                       with its certificate), dm:<publicKeyBase64>:<publicKeyBase64>, or a conversation id. --number: the
//                                                       channel's number (0 to 7), for a channel's Broadcast. Prints "pending", "approved [number N]", ...
//   webanswer <approve|deny|withdraw|forget> <what> <conversation> --keyfile <adminFile>
//                                                       the admin's answer; withdraw takes an approval back. Prints "approved [number N]" or "denied"
//   webstatus <what> <conversation> --keyfile <file>    prints "none", "pending [mine]", "approved [number N]", "denied" or "not a member"
//                                                       (webask, webanswer and webstatus exit 3 when refused: "refused: HTTP N <code>")
//   pushsub --keyfile <file> [--endpoint <name>] [--directs] [--muted <peerPublicKeyHex>] [--channel <name>:<pskBase64>]
//                                                       registers a stubbed Web Push subscription (a channel by its Direct side; endpoint on the fake push service,
//                                                       FAKEPUSH_PORT, default 5199; a made-up P-256 key and 16-byte auth) over POST /push/subscribe
//   fakepush [--out <file>]                             the fake push service: records Web Push POSTs (Topic, TTL, size; the body is encrypted)
//                                                       in <file> (default $REG_RUN/fakepush.jsonl) until killed; GET /received lists them
//   pushlog [--out <file>] [--topic <t>] [--path <p>]   prints what the fake push service recorded, then "N pushes"
//   weblisten [--channel <name>:<pskBase64>] [--keyfile <file>] [--seconds N]
//                                                       a web session on the relay's WebSocket (RELAY_WS): counts the live mesh packets it hears ("N packets").
//                                                       With --channel it also holds that Direct channel with its member-proof: "listening", then a "got <kind>
//                                                       from <key> id N ..." line for each message and "N messages, N packets" (exit 3: refused)
//   websay <name>:<pskBase64> <text> [--keyfile <file>]  a web session that holds the Direct channel and publishes a sealed text on web/1/ch/text/...:
//                                                       "sent id N" (exit 3: refused)
//
// --keyfile <file> is the base64 private key of an identity (default for webstream, weblink, weblisten and websay: a fresh, anonymous one). On nodeinfo / text /
// dm / position / posreq / inforeq it makes the radio hold that key instead of the seed's (a person with one key on a radio and in the web app).
//
// Options (anywhere after the command): --precision <bits> sets the position's precision bits (the map's privacy
// circle); --channel <name>:<pskBase64> sends nodeinfo / text / position on that channel
// instead of LongFast with the default key ("AQ=="); --short <name> sets the NodeInfo short name (default: the first
// four characters of the long name). --await <seconds> (posreq / inforeq): after sending, listen on the same channel as a
// radio would (subscribed to the relay) and print the first reply addressed to this radio, decoded:
// "reply POSITION_APP from !a to !b request_id N sent N channel C lat L lon L bits B", or "reply NODEINFO_APP ... name N" (exit 0), or
// "no reply" (exit 3).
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
        if (args[i] == "--directs") options["directs"] = "1";
        else if (args[i] == "--emoji") options["emoji"] = "1";
        else if (args[i] == "--noproof") options["noproof"] = "1";
        else if (args[i] == "--position" && i + 2 < args.Length) { options["position"] = args[++i]; options["positionLon"] = args[++i]; }
        else if (args[i] is "--reply" or "--to" or "--side" or "--number" or "--channel" or "--short" or "--precision" or "--await" or "--starts" or "--keyfile" or "--endpoint" or "--out" or "--topic" or "--path" or "--seconds" or "--buckets" or "--dm" or "--conv" or "--muted" or "--stamp" && i + 1 < args.Length) options[args[i][2..]] = args[++i];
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
        case "nodeinfo" or "text" or "dm" or "position" or "waypoint" or "neighbors" or "posreq" or "inforeq": return await PublishAsync(args, options);
        case "dmwait": return await AnswerAsync(args, options);
        case "crowd" or "fill": return await PublishManyAsync(args, options);
        case "webstream":
            {
                var identity = WebKey(options, fresh: true);
                var me = PKIEncryption.GetPublicKeyFromPrivateKey(identity);
                var starts = int.Parse(options.GetValueOrDefault("starts", "12"), System.Globalization.CultureInfo.InvariantCulture);
                if (options.TryGetValue("conv", out var raw)) return await WebCommands.PageAllAsync(identity, new ConversationProof(raw), null, starts, null, null);
                if (options.TryGetValue("dm", out var peer))
                    return await WebCommands.PageAllAsync(identity, new ConversationProof(KeyedConversationId.Direct(me, Convert.FromBase64String(peer)).ToString()), null, starts, null, null);
                var direct = WebCommands.DirectSide(WebChannel(options), me, !options.ContainsKey("noproof"));
                return await WebCommands.PageAllAsync(identity, ChannelSide(options, me), direct, starts,
                    options.TryGetValue("keyfile", out var ownKey) ? new StampFile(ownKey) : null, options.GetValueOrDefault("stamp"));
            }
        case "weblink": return await WebCommands.LinkAsync(WebKey(options, fresh: true), WebCommands.ParseChannel(Arg(args, 1), allowKeyless: true));
        case "convid": return WebCommands.PrintConversationId(Arg(args, 1));
        case "webask":
            return await WebCommands.AskAsync(WebKey(options, fresh: false), Arg(args, 1), Arg(args, 2),
                options.TryGetValue("number", out var number) ? int.Parse(number, System.Globalization.CultureInfo.InvariantCulture) : null);
        case "webanswer": return await WebCommands.AnswerAsync(WebKey(options, fresh: false), Arg(args, 1), Arg(args, 2), Arg(args, 3));
        case "webstatus": return await WebCommands.StatusAsync(WebKey(options, fresh: false), Arg(args, 1), Arg(args, 2));
        case "websay": return await WebCommands.SayAsync(WebKey(options, fresh: true), WebCommands.ParseChannel(Arg(args, 1), allowKeyless: true), Arg(args, 2));
        case "webusage": return await WebCommands.UsageOfDirectAsync(WebKey(options, fresh: false), Arg(args, 1), Arg(args, 2), int.Parse(options.GetValueOrDefault("seconds", "0"), System.Globalization.CultureInfo.InvariantCulture), int.Parse(options.GetValueOrDefault("buckets", "1"), System.Globalization.CultureInfo.InvariantCulture));
        case "pushsub":
            return await WebCommands.PushSubscribeAsync(WebKey(options, fresh: false), options.GetValueOrDefault("endpoint", "sub"), options.ContainsKey("directs"),
                options.ContainsKey("channel") ? [WebChannel(options)] : [], options.GetValueOrDefault("muted"));
        case "fakepush": return await WebCommands.FakePushAsync(options.GetValueOrDefault("out", FakePushFile()));
        case "pushlog": return WebCommands.PushLog(options.GetValueOrDefault("out", FakePushFile()), options.GetValueOrDefault("topic"), options.GetValueOrDefault("path"));
        case "weblisten": return await WebCommands.ListenAsync(WebKey(options, fresh: true), options.ContainsKey("channel") ? WebChannel(options) : null, int.Parse(options.GetValueOrDefault("seconds", "5"), System.Globalization.CultureInfo.InvariantCulture));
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
    Console.Error.WriteLine("usage: keygen <dir> | key <seed> | nodeinfo <from> <seed> <name> | text <from> <seed> <text> [--reply <id> [--emoji]] | dm <from> <seed> <toHex> <toPublicKeyBase64> <text> [--reply <id> [--emoji]] [--position <lat> <lon> [--precision <bits>]] | dmwait <from> <seed> <peerPubKeyBase64> <ack|nokey|silent>[,...] --await <seconds> | position <from> <seed> <lat> <lon> | neighbors <from> <seed> <nodeHex:snr>... | posreq <from> <seed> <toHex> | inforeq <from> <seed> <toHex> <name> | crowd nodeinfo|dm <prefix> <count> [<toHex> <toPublicKeyBase64>] | fill <from> <seed> <count> <text> | webstream --channel <name>:<pskBase64> --side <direct|broadcast> [--starts N] [--keyfile <file>] [--stamp <text>] [--noproof] | webstream --dm <peerPubKeyBase64> [--keyfile <file>] | webstream --conv <conversationId> [--keyfile <file>] | weblink <name>:<pskBase64> [--keyfile <file>] | webask <what> <conversation> --keyfile <file> [--number <0-7>] | webanswer <approve|deny|withdraw> <what> <conversation> --keyfile <adminFile> | webstatus <what> <conversation> --keyfile <file> | webusage --keyfile <adminFile> <keyABase64> <keyBBase64> [--seconds <s> [--buckets <1|2>]] | convid <name>:<pskBase64> | pushsub --keyfile <file> [--endpoint <name>] [--directs] [--muted <peerPubKeyHex>] [--channel <name>:<pskBase64>] | fakepush [--out <file>] | pushlog [--out <file>] [--topic <t>] [--path <p>] | weblisten [--channel <name>:<pskBase64>] [--keyfile <file>] [--seconds N] | websay <name>:<pskBase64> <text> [--keyfile <file>]  [--precision <bits>] [--channel <name>:<pskBase64>] [--short <name>] [--await <seconds>]");
    return 2;
}

static string FakePushFile() => Path.Combine(Environment.GetEnvironmentVariable("REG_RUN") ?? "run", "fakepush.jsonl");

// A text as a radio sends it; --reply <id> answers that message, and with --emoji the text is a reaction to it (Meshtastic's Data.emoji = 1).
static Data TextData(string text, Dictionary<string, string> options) => new()
{
    Portnum = PortNum.TextMessageApp, Bitfield = 1, Payload = ByteString.CopyFromUtf8(text),
    ReplyId = options.TryGetValue("reply", out var reply) ? uint.Parse(reply) : 0,
    Emoji = options.ContainsKey("emoji") ? 1u : 0u,
};

static string PortName(PortNum port) => port switch { PortNum.PositionApp => "POSITION_APP", PortNum.TextMessageApp => "TEXT_MESSAGE_APP", _ => port.ToString() };

static string Arg(string[] args, int i) => args.Length > i ? args[i] : throw new ArgumentException($"Missing argument {i}.");

static string Hex(uint node) => $"!{node:x8}";

static (byte[] Private, byte[] Public) SeededKey(string seed)
{
    var priv = SHA256.HashData(Encoding.UTF8.GetBytes("relaymessenger-regression-radio-" + seed));
    return (priv, PKIEncryption.GetPublicKeyFromPrivateKey(priv));
}

static (byte[] Private, byte[] Public) KeyOfFile(string file)
{
    var priv = Convert.FromBase64String(File.ReadAllText(file).Trim());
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

static byte ChannelHash(string name, byte[] key)
{
    byte hash = 0;
    foreach (var b in Encoding.UTF8.GetBytes(name)) hash ^= b;
    foreach (var b in key) hash ^= b;
    return hash;
}

// A web session's identity: the key in --keyfile (base64 private key), else a fresh one (anonymous at the relay).
static byte[] WebKey(Dictionary<string, string> options, bool fresh)
{
    if (options.TryGetValue("keyfile", out var file)) return Convert.FromBase64String(File.ReadAllText(file).Trim());
    return fresh ? PKIEncryption.GeneratePrivateKey() : throw new ArgumentException("--keyfile <file> is needed.");
}

static int KeyGen(string[] args)
{
    var dir = Arg(args, 1);
    Directory.CreateDirectory(dir);
    var priv = PKIEncryption.GeneratePrivateKey();
    var pub = PKIEncryption.GetPublicKeyFromPrivateKey(priv);
    File.WriteAllText(Path.Combine(dir, "admin.key"), Convert.ToBase64String(priv));
    File.WriteAllText(Path.Combine(dir, "admin.pub"), Convert.ToBase64String(pub));
    var services = PKIEncryption.GeneratePrivateKey();
    File.WriteAllText(Path.Combine(dir, "services.key"), Convert.ToBase64String(services));
    File.WriteAllText(Path.Combine(dir, "services.pub"), Convert.ToBase64String(PKIEncryption.GetPublicKeyFromPrivateKey(services)));
    Console.WriteLine($"{Convert.ToBase64String(pub)} {Hex(MeshNodeNumber.FromPublicKey(pub))}");
    return 0;
}

static async Task<int> PublishAsync(string[] args, Dictionary<string, string> options)
{
    var mode = args[0];
    // With --keyfile the radio holds a web app's key (the same person on a radio and in the app); the seed is then not used.
    var (priv, pub) = options.ContainsKey("keyfile") ? KeyOfFile(options["keyfile"]) : SeededKey(Arg(args, 2));
    var from = Arg(args, 1) == "canon" ? MeshNodeNumber.FromPublicKey(pub) : Convert.ToUInt32(Arg(args, 1).TrimStart('!'), 16);
    if (!MeshNodeNumber.IsUsable(from)) throw new ArgumentException("Not a usable node number.");
    var id = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
    MeshPacket packet;
    MeshPacket? positionFirst = null;
    string channelId;
    byte[]? channelKey = null;
    byte channelHash = 0;
    if (mode == "dm")
    {
        var to = Convert.ToUInt32(Arg(args, 3).TrimStart('!'), 16);
        var data = TextData(Arg(args, 5), options);
        packet = new MeshPacket
        {
            WantAck = options.ContainsKey("await"),
            From = from, To = to, Id = id, HopLimit = 3, HopStart = 3, PkiEncrypted = true, PublicKey = ByteString.CopyFrom(pub),
            Encrypted = ByteString.CopyFrom(PKIEncryption.Encrypt(priv, Convert.FromBase64String(Arg(args, 4)), data.ToByteArray(), id, from)),
        };
        channelId = "PKI";
        // --position <lat> <lon> [--precision <bits>]: a PKI position goes first (POSITION_APP to the node, no want_ack, no want_response), then the text.
        if (options.TryGetValue("position", out var latText))
        {
            var posId = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
            var posData = new Data
            {
                Portnum = PortNum.PositionApp, Bitfield = 1,
                Payload = new Position
                {
                    LatitudeI = (int)Math.Round(double.Parse(latText, System.Globalization.CultureInfo.InvariantCulture) * 1e7),
                    LongitudeI = (int)Math.Round(double.Parse(options["positionLon"], System.Globalization.CultureInfo.InvariantCulture) * 1e7),
                    Time = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    PrecisionBits = options.TryGetValue("precision", out var posBits) ? uint.Parse(posBits) : 32,
                }.ToByteString(),
            };
            positionFirst = new MeshPacket
            {
                From = from, To = to, Id = posId, HopLimit = 3, HopStart = 3, PkiEncrypted = true, PublicKey = ByteString.CopyFrom(pub),
                Encrypted = ByteString.CopyFrom(PKIEncryption.Encrypt(priv, Convert.FromBase64String(Arg(args, 4)), posData.ToByteArray(), posId, from)),
            };
        }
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
            "waypoint" => new Data
            {
                Portnum = PortNum.WaypointApp, Bitfield = 1,
                Payload = new Waypoint
                {
                    Id = id,
                    LatitudeI = (int)Math.Round(double.Parse(Arg(args, 3), System.Globalization.CultureInfo.InvariantCulture) * 1e7),
                    LongitudeI = (int)Math.Round(double.Parse(Arg(args, 4), System.Globalization.CultureInfo.InvariantCulture) * 1e7),
                    Name = Arg(args, 5), Expire = int.MaxValue,
                }.ToByteString(),
            },
            "neighbors" => NeighborsData(args, from),
            "posreq" => new Data
            {
                Portnum = PortNum.PositionApp, Bitfield = 1, WantResponse = true,
                Payload = new Position { Time = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds() }.ToByteString(),
            },
            "inforeq" => new Data
            {
                Portnum = PortNum.NodeinfoApp, Bitfield = 1, WantResponse = true,
                Payload = new User
                {
                    Id = Hex(from), LongName = Arg(args, 4), ShortName = options.TryGetValue("short", out var reqShort) ? reqShort : Arg(args, 4)[..Math.Min(4, Arg(args, 4).Length)],
                    HwModel = HardwareModel.HeltecV3, PublicKey = ByteString.CopyFrom(pub),
                }.ToByteString(),
            },
            _ => TextData(Arg(args, 3), options),
        };
        var (channelName, key) = Channel(options);
        byte hash = 0;
        foreach (var b in Encoding.UTF8.GetBytes(channelName)) hash ^= b;
        foreach (var b in key) hash ^= b;
        var toNode = mode is "posreq" or "inforeq" ? Arg(args, 3) : options.GetValueOrDefault("to");
        packet = new MeshPacket
        {
            From = from, To = toNode is null ? 0xFFFFFFFF : Convert.ToUInt32(toNode.TrimStart('!'), 16), Channel = hash, Id = id, HopLimit = 3, HopStart = 3,
            RxTime = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Encrypted = ByteString.CopyFrom(AesCtr(key, data.ToByteArray(), id, from)),
        };
        channelId = channelName;
        channelKey = key;
        channelHash = hash;
    }

    var (host, port) = RadioEndpoint();
    var (user, pass) = RadioLogin();
    var envelope = new ServiceEnvelope { Packet = packet, ChannelId = channelId, GatewayId = Hex(from) };
    using var client = new MqttClientFactory().CreateMqttClient();
    await client.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer(host, port).WithCredentials(user, pass)
        .WithClientId("regression-radio-" + Guid.NewGuid().ToString("N")[..8]).Build());
    // A radio hears the channel from the relay: with --await we subscribe first and decode what is addressed to us.
    var waitSeconds = options.TryGetValue("await", out var awaitText) ? int.Parse(awaitText, System.Globalization.CultureInfo.InvariantCulture) : 0;
    var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    if (waitSeconds > 0 && channelKey is not null)
    {
        client.ApplicationMessageReceivedAsync += e =>
        {
            try
            {
                var heard = ServiceEnvelope.Parser.ParseFrom(e.ApplicationMessage.Payload.ToArray());
                var p = heard.Packet;
                if (p is null || p.From == from || p.To != from || p.Channel != channelHash || p.Encrypted.IsEmpty) return Task.CompletedTask;
                var d = Data.Parser.ParseFrom(AesCtr(channelKey, p.Encrypted.ToByteArray(), p.Id, p.From));
                var common = $"from {Hex(p.From)} to {Hex(p.To)} request_id {d.RequestId} sent {id} channel {heard.ChannelId}";
                if (d.Portnum == PortNum.PositionApp)
                {
                    var pos = Position.Parser.ParseFrom(d.Payload);
                    reply.TrySetResult($"reply POSITION_APP {common} lat {pos.LatitudeI / 1e7:F5} lon {pos.LongitudeI / 1e7:F5} bits {pos.PrecisionBits}");
                }
                else if (d.Portnum == PortNum.NodeinfoApp)
                    reply.TrySetResult($"reply NODEINFO_APP {common} name {User.Parser.ParseFrom(d.Payload).LongName}");
            }
            catch (Exception ex) when (ex is InvalidProtocolBufferException or ArgumentException) { } // not ours to read
            return Task.CompletedTask;
        };
        await client.SubscribeAsync(new MqttTopicFilterBuilder().WithTopic($"msh/US/2/e/{channelId}/#").Build());
    }
    var acks = new List<string>();
    if (waitSeconds > 0 && mode == "dm")
    {
        client.ApplicationMessageReceivedAsync += e =>
        {
            try
            {
                var p = ServiceEnvelope.Parser.ParseFrom(e.ApplicationMessage.Payload.ToArray()).Packet;
                if (p is null || p.From != packet.To || p.To != from || p.Encrypted.IsEmpty) return Task.CompletedTask;
                var d = Data.Parser.ParseFrom(PKIEncryption.Decrypt(priv, Convert.FromBase64String(Arg(args, 4)), p.Encrypted.ToByteArray(), p.Id, p.From));
                if (d.Portnum != PortNum.RoutingApp) return Task.CompletedTask;
                var routing = Routing.Parser.ParseFrom(d.Payload);
                lock (acks) acks.Add($"ack {routing.ErrorReason} of packet {d.RequestId} hops {p.HopLimit}");
            }
            catch (Exception) { } // not ours to read
            return Task.CompletedTask;
        };
        await client.SubscribeAsync(new MqttTopicFilterBuilder().WithTopic("msh/US/2/e/PKI/#").Build());
    }
    if (positionFirst is not null)
    {
        await client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic($"msh/US/2/e/{channelId}/{Hex(from)}")
            .WithPayload(new ServiceEnvelope { Packet = positionFirst, ChannelId = channelId, GatewayId = Hex(from) }.ToByteArray()).Build());
        await Task.Delay(300);
    }
    await client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic($"msh/US/2/e/{channelId}/{Hex(from)}").WithPayload(envelope.ToByteArray()).Build());
    Console.WriteLine($"{mode} from {Hex(from)} (key {Hex(MeshNodeNumber.FromPublicKey(pub))}) id {id}");
    var code = 0;
    if (waitSeconds > 0 && mode == "dm")
    {
        await Task.Delay(TimeSpan.FromSeconds(waitSeconds));
        lock (acks)
        {
            foreach (var a in acks) Console.WriteLine(a);
            Console.WriteLine($"{acks.Count} acks");
            if (acks.Count == 0) code = 3;
        }
    }
    else if (waitSeconds > 0)
    {
        var finished = await Task.WhenAny(reply.Task, Task.Delay(TimeSpan.FromSeconds(waitSeconds)));
        Console.WriteLine(finished == reply.Task ? reply.Task.Result : "no reply");
        if (finished != reply.Task) code = 3;
    }
    await client.DisconnectAsync();
    return code;
}

// dmwait: a radio that answers the DMs sent to it as firmware does (ReliableRouter::sniffReceived), for --await seconds. The answer is a routing
// packet on the channel (not sealed for the sender), addressed to the sender, naming the DM's id; an acknowledgment asks for one in turn, an error does not. What reaches the radio is printed
// so a script can check both sides: whether the DM asked for an acknowledgment and with which hop limit, the app's acknowledgment of the radio's
// own answer, and the NodeInfo the app sends after PKI_UNKNOWN_PUBKEY.
static async Task<int> AnswerAsync(string[] args, Dictionary<string, string> options)
{
    var (priv, pub) = options.ContainsKey("keyfile") ? KeyOfFile(options["keyfile"]) : SeededKey(Arg(args, 2));
    var from = Arg(args, 1) == "canon" ? MeshNodeNumber.FromPublicKey(pub) : Convert.ToUInt32(Arg(args, 1).TrimStart('!'), 16);
    if (!MeshNodeNumber.IsUsable(from)) throw new ArgumentException("Not a usable node number.");
    var peerKey = Convert.FromBase64String(Arg(args, 3));
    var answers = Arg(args, 4).Split(',');
    if (answers.Any(a => a is not ("ack" or "nokey" or "silent"))) throw new ArgumentException("The answers are ack, nokey or silent.");
    var seconds = int.Parse(options.TryGetValue("await", out var awaited) ? awaited : "10", System.Globalization.CultureInfo.InvariantCulture);
    var (channelName, channelKey) = Channel(options);
    var channelHash = ChannelHash(channelName, channelKey);

    var (host, port) = RadioEndpoint();
    var (user, pass) = RadioLogin();
    using var client = new MqttClientFactory().CreateMqttClient();
    await client.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer(host, port).WithCredentials(user, pass)
        .WithClientId("regression-radio-" + Guid.NewGuid().ToString("N")[..8]).Build());
    var lines = new List<string>();
    var ours = new HashSet<uint>(); // the ids of this radio's own answers
    var seen = new HashSet<uint>(); // the DMs already answered: the relay hands a packet over once, a resend has a new id
    int dms = 0, acks = 0, infos = 0, asked = 0;
    client.ApplicationMessageReceivedAsync += async e =>
    {
        try
        {
            var heard = ServiceEnvelope.Parser.ParseFrom(e.ApplicationMessage.Payload.ToArray());
            var p = heard.Packet;
            if (p is null || p.From == from || p.To != from || p.Encrypted.IsEmpty) return;
            if (heard.ChannelId == "PKI")
            {
                // Every DM is read and printed with its port; only a packet that asks (want_ack) is answered, as firmware does (a position goes unanswered).
                int n = 0;
                lock (lines) { if (!seen.Add(p.Id)) return; dms++; if (p.WantAck) n = asked++; }
                var answer = answers[Math.Min(n, answers.Length - 1)];
                var what = "";
                try
                {
                    var read = Data.Parser.ParseFrom(PKIEncryption.Decrypt(priv, peerKey, p.Encrypted.ToByteArray(), p.Id, p.From));
                    what = $" port {PortName(read.Portnum)}";
                    if (read.Portnum == PortNum.PositionApp)
                    {
                        var pos = Position.Parser.ParseFrom(read.Payload);
                        what += $" lat {pos.LatitudeI / 1e7:F5} lon {pos.LongitudeI / 1e7:F5} bits {pos.PrecisionBits}";
                    }
                    else if (read.Portnum == PortNum.TextMessageApp) what += $" text {read.Payload.ToStringUtf8()}";
                }
                catch (Exception ex) when (ex is CryptographicException or ArgumentException or InvalidProtocolBufferException or InvalidOperationException) { what = " port unreadable"; }
                lock (lines) lines.Add($"dm from {Hex(p.From)} id {p.Id} want_ack {(p.WantAck ? "true" : "false")} hop_limit {p.HopLimit} hop_start {p.HopStart}{what}");
                if (answer == "silent" || !p.WantAck) return;
                var routing = new Routing { ErrorReason = answer == "ack" ? Routing.Types.Error.None : Routing.Types.Error.PkiUnknownPubkey };
                var data = new Data { Portnum = PortNum.RoutingApp, Bitfield = 1, RequestId = p.Id, Payload = routing.ToByteString() };
                var id = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
                lock (lines) { ours.Add(id); lines.Add($"answered {(answer == "ack" ? "ack" : "nokey")} of packet {p.Id}"); }
                var reply = new MeshPacket
                {
                    From = from, To = p.From, Channel = channelHash, Id = id, HopLimit = 3, HopStart = 3, WantAck = answer == "ack",
                    RxTime = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Encrypted = ByteString.CopyFrom(AesCtr(channelKey, data.ToByteArray(), id, from)),
                };
                await client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic($"msh/US/2/e/{channelName}/{Hex(from)}")
                    .WithPayload(new ServiceEnvelope { Packet = reply, ChannelId = channelName, GatewayId = Hex(from) }.ToByteArray()).Build());
            }
            else if (p.Channel == channelHash)
            {
                var d = Data.Parser.ParseFrom(AesCtr(channelKey, p.Encrypted.ToByteArray(), p.Id, p.From));
                lock (lines)
                {
                    if (d.Portnum == PortNum.RoutingApp && ours.Contains(d.RequestId))
                    {
                        acks++;
                        lines.Add($"ack {Routing.Parser.ParseFrom(d.Payload).ErrorReason} of packet {d.RequestId} hops {p.HopLimit}");
                    }
                    else if (d.Portnum == PortNum.NodeinfoApp)
                    {
                        infos++;
                        lines.Add($"nodeinfo from {Hex(p.From)} to {Hex(p.To)} name {User.Parser.ParseFrom(d.Payload).LongName}");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or ArgumentException or CryptographicException or InvalidOperationException) { } // not ours to read
    };
    await client.SubscribeAsync(new MqttTopicFilterBuilder().WithTopic("msh/US/2/e/#").Build());
    Console.WriteLine($"listening as {Hex(from)} (key {Hex(MeshNodeNumber.FromPublicKey(pub))}) answers {string.Join(',', answers)}");
    Console.Out.Flush();
    await Task.Delay(TimeSpan.FromSeconds(seconds));
    lock (lines)
    {
        foreach (var l in lines) Console.WriteLine(l);
        Console.WriteLine($"{dms} dms, {acks} acks, {infos} nodeinfos");
    }
    await client.DisconnectAsync();
    return 0;
}

// crowd / fill: many packets on one connection (a test that needs dozens of senders or thousands of texts).
static async Task<int> PublishManyAsync(string[] args, Dictionary<string, string> options)
{
    var crowd = args[0] == "crowd";
    var (channelName, channelKey) = Channel(options);
    var hash = ChannelHash(channelName, channelKey);
    var (host, port) = RadioEndpoint();
    var (user, pass) = RadioLogin();
    using var client = new MqttClientFactory().CreateMqttClient();
    await client.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer(host, port).WithCredentials(user, pass)
        .WithClientId("regression-radio-" + Guid.NewGuid().ToString("N")[..8]).Build());
    var baseId = RandomNumberGenerator.GetInt32(1, int.MaxValue / 2);
    var sent = 0;
    async Task Publish(MeshPacket packet, string channelId, uint from)
    {
        var envelope = new ServiceEnvelope { Packet = packet, ChannelId = channelId, GatewayId = Hex(from) };
        await client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic($"msh/US/2/e/{channelId}/{Hex(from)}").WithPayload(envelope.ToByteArray()).Build());
        sent++;
    }
    MeshPacket OnChannel(Data data, uint from) => new()
    {
        From = from, To = 0xFFFFFFFF, Channel = hash, Id = (uint)(baseId + sent), HopLimit = 3, HopStart = 3,
        RxTime = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Encrypted = ByteString.CopyFrom(AesCtr(channelKey, data.ToByteArray(), (uint)(baseId + sent), from)),
    };

    var count = int.Parse(Arg(args, 3), System.Globalization.CultureInfo.InvariantCulture);
    if (crowd)
    {
        var kind = Arg(args, 1);
        var prefix = Arg(args, 2);
        var senders = new List<string>();
        for (var j = 1; senders.Count < count; j++)
        {
            var (priv, pub) = SeededKey(prefix + j);
            var from = MeshNodeNumber.FromPublicKey(pub);
            if (!MeshNodeNumber.IsUsable(from)) continue; // the next seed
            var n = senders.Count + 1;
            senders.Add($"{Hex(from)}:{Convert.ToBase64String(pub)}");
            if (kind == "dm")
            {
                var to = Convert.ToUInt32(Arg(args, 4).TrimStart('!'), 16);
                var data = new Data { Portnum = PortNum.TextMessageApp, Payload = ByteString.CopyFromUtf8($"{prefix} dm {n}"), Bitfield = 1 };
                var id = (uint)(baseId + sent);
                await Publish(new MeshPacket
                {
                    From = from, To = to, Id = id, HopLimit = 3, HopStart = 3, PkiEncrypted = true, PublicKey = ByteString.CopyFrom(pub),
                    Encrypted = ByteString.CopyFrom(PKIEncryption.Encrypt(priv, Convert.FromBase64String(Arg(args, 5)), data.ToByteArray(), id, from)),
                }, "PKI", from);
            }
            else
            {
                var data = new Data
                {
                    Portnum = PortNum.NodeinfoApp, Bitfield = 1,
                    Payload = new User { Id = Hex(from), LongName = $"{prefix} {n}", ShortName = $"C{n % 100:00}", HwModel = HardwareModel.HeltecV3, PublicKey = ByteString.CopyFrom(pub) }.ToByteString(),
                };
                await Publish(OnChannel(data, from), channelName, from);
            }
        }
        Console.WriteLine($"crowd {kind} {sent} senders: {string.Join(' ', senders)}");
    }
    else
    {
        var (_, pub) = SeededKey(Arg(args, 2));
        var from = Arg(args, 1) == "canon" ? MeshNodeNumber.FromPublicKey(pub) : Convert.ToUInt32(Arg(args, 1).TrimStart('!'), 16);
        if (!MeshNodeNumber.IsUsable(from)) throw new ArgumentException("Not a usable node number.");
        var text = Arg(args, 4);
        for (var n = 1; n <= count; n++)
            await Publish(OnChannel(new Data { Portnum = PortNum.TextMessageApp, Bitfield = 1, Payload = ByteString.CopyFromUtf8($"{text} {n}") }, from), channelName, from);
        Console.WriteLine($"fill {sent} texts from {Hex(from)}");
    }
    await client.DisconnectAsync();
    return 0;
}

// A web session's or web client's --channel: any channel, one with no key too.
static (string Name, byte[] Key) WebChannel(Dictionary<string, string> options)
    => WebCommands.ParseChannel(options.TryGetValue("channel", out var c) ? c : throw new ArgumentException("--channel <name>:<pskBase64> is needed."), allowKeyless: true);

// The side of a channel that webstream pages: each side is stored on its own.
static ConversationProof ChannelSide(Dictionary<string, string> options, byte[] memberKey)
{
    var withProof = !options.ContainsKey("noproof");
    return options.GetValueOrDefault("side") switch
    {
        "direct" => WebCommands.DirectSide(WebChannel(options), memberKey, withProof),
        "broadcast" => WebCommands.BroadcastSide(WebChannel(options), memberKey, withProof),
        _ => throw new ArgumentException("--side direct|broadcast is needed."),
    };
}

// The channel to send on (--channel <name>:<pskBase64>, default LongFast "AQ=="), with its PSK expanded as Meshtastic
// does: one byte N selects the default key with its last byte bumped by N-1; 16 or 32 bytes are used as they are.
static (string Name, byte[] Key) Channel(Dictionary<string, string> options)
    => WebCommands.ParseChannel(options.TryGetValue("channel", out var c) ? c : "LongFast:AQ==", allowKeyless: false);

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
    var path = Path.Combine(dir.FullName, "src", "RelayMessenger.Server.RelayBroker", "appsettings.Development.json");
    using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
    var device = doc.RootElement.GetProperty("RelayAuth").GetProperty("Device");
    return (device.GetProperty("Username").GetString()!, device.GetProperty("Password").GetString()!);
}
