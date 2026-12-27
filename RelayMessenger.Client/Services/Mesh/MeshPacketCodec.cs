using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.Mesh;

/// <summary>A configured channel: display name plus the expanded AES key (empty = unencrypted).</summary>
public sealed record MeshChannel(string Name, byte[] Key)
{
    public byte Hash => MeshCrypto.ChannelHash(Name, Key);

    /// <summary>Creates a channel from a name and a base64 PSK ("AQ==" = default key).</summary>
    public static MeshChannel FromBase64(string name, string base64Psk) => new(name, MeshCrypto.ExpandPsk(base64Psk));
}

/// <summary>
/// This browser's node identity. Only the private key and the names are chosen: the public key follows from the private
/// key, and the node number from the public key (<see cref="MeshNodeNumber.FromPublicKey"/>, as Meshtastic firmware 2.8
/// numbers nodes), so the three can never disagree. Made with <see cref="FromPrivateKey"/>; <c>with</c> changes only the names.
/// </summary>
public sealed record MeshIdentity
{
    private MeshIdentity(byte[] privateKey, string longName, string shortName)
    {
        PrivateKey = privateKey;
        PublicKey = MeshCrypto.PublicKeyFromPrivate(privateKey);
        NodeNum = MeshNodeNumber.FromPublicKey(PublicKey);
        LongName = longName;
        ShortName = shortName;
    }

    /// <summary>The identity of this X25519 private key (32 bytes); <see cref="ArgumentException"/> for any other length.</summary>
    public static MeshIdentity FromPrivateKey(byte[] privateKey, string longName, string shortName)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        if (privateKey.Length != 32) throw new ArgumentException("A private key is 32 bytes.", nameof(privateKey));
        return new MeshIdentity(privateKey.ToArray(), longName ?? string.Empty, shortName ?? string.Empty);
    }

    /// <summary><c>crc32(PublicKey)</c>.</summary>
    public uint NodeNum { get; }
    public byte[] PrivateKey { get; }
    public byte[] PublicKey { get; }
    public string LongName { get; init; }
    public string ShortName { get; init; }
    public string UserId => MeshPacketCodec.FormatNodeId(NodeNum);
}

/// <summary>
/// An outbound MQTT publish: Meshtastic <c>ServiceEnvelope</c> bytes for <c>Topic</c>, and the app headers (MQTT 5 user
/// properties, docs/no-server-keys-plan.md §2.4) that go with it. The headers are public: a signature, a public key, a key id. A
/// radio speaks MQTT 3.1.1 and neither sends nor receives one; the payload is untouched.
/// </summary>
public sealed record MeshPublish(string Topic, byte[] Payload, MeshPacket Packet, IReadOnlyDictionary<string, string> Headers)
{
    /// <summary>No headers: everything of a channel but its texts.</summary>
    public static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    /// <summary>A publish with no headers (a packet is built with its headers, <see cref="MeshPacketCodec"/>).</summary>
    public MeshPublish(string topic, byte[] payload, MeshPacket packet) : this(topic, payload, packet, NoHeaders) { }
}

/// <summary>Result of decoding an inbound <c>ServiceEnvelope</c>.</summary>
public sealed record DecodedMeshPacket(
    ServiceEnvelope Envelope,
    MeshPacket Packet,
    Data? Data,
    string? ChannelName,
    bool IsPki,
    DateTime? RelayTimeUtc = null)
{
    /// <summary>True when the payload could be read (it was plaintext or we held the key).</summary>
    public bool IsDecoded => Data is not null;
}

/// <summary>
/// Builds and parses Meshtastic MQTT <c>ServiceEnvelope</c> payloads (topic <c>msh/{region}/2/e/{channel}/{!gateway}</c>).
/// Binary protobuf only; no JSON on <c>msh/</c>.
/// </summary>
public static class MeshPacketCodec
{
    public const uint BroadcastAddress = 0xFFFFFFFF;
    public const string PkiChannelId = "PKI";
    public const uint DefaultHopLimit = 3;
    /// <summary><c>Data.bitfield</c> bit 0: the sender allows this packet to be uplinked to MQTT.</summary>
    public const uint BitfieldOkToMqtt = 1;

    public static string FormatNodeId(uint nodeNum) => $"!{nodeNum:x8}";

    /// <summary>Uplink topic for a channel: <c>msh/{region}/2/e/{channel}/{!gateway}</c>.</summary>
    public static string EnvelopeTopic(string region, string channelId, uint gatewayNode)
        => $"msh/{region}/2/e/{channelId}/{FormatNodeId(gatewayNode)}";

    /// <summary>Wildcard subscription covering all encrypted envelopes in a region.</summary>
    public static string RegionSubscription(string region) => $"msh/{region}/2/e/#";

    /// <summary>
    /// Builds a channel-encrypted (or plaintext, for keyless channels) packet. <paramref name="signText"/>: the channel's keys
    /// (<see cref="DirectChannelKeys"/>, which a channel without a PSK has too), given for a text only (never a reaction, a position, a
    /// NodeInfo or an acknowledgment): the publish then carries <c>app-kind</c>, <c>app-chan</c> and <c>app-sig</c> (the signature
    /// binds our key, this packet id and the channel's name), which is how a server knows to alert without reading anything.
    /// </summary>
    public static MeshPublish BuildChannelPacket(string region, MeshIdentity me, MeshChannel channel, Data data, uint to = BroadcastAddress, uint? packetId = null, uint hopLimit = DefaultHopLimit,
        DirectChannelKey? signText = null)
    {
        ArgumentNullException.ThrowIfNull(me);
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(data);

        var id = packetId ?? MeshCrypto.NewPacketId();
        var packet = NewPacket(me.NodeNum, to, id, hopLimit);
        packet.Channel = channel.Hash;

        PrepareData(data);
        // A keyless channel is sent as a radio does: the "encrypted" field, holding the bytes as they are (firmware
        // CryptoEngine::encryptPacket does nothing without a key). A radio with MQTT encryption_enabled ignores the decoded form.
        packet.Encrypted = ByteString.CopyFrom(channel.Key.Length == 0
            ? data.ToByteArray()
            : MeshCrypto.TransformChannel(data.ToByteArray(), channel.Key, me.NodeNum, id));

        return Wrap(EnvelopeTopic(region, channel.Name, me.NodeNum), packet, channel.Name, me.NodeNum,
            signText is null ? MeshPublish.NoHeaders : ChannelTextHeaders(signText, me, id, channel.Name));
    }

    /// <summary><c>app-kind</c>, <c>app-chan</c> and <c>app-sig</c> of a channel text (§2.4).</summary>
    private static Dictionary<string, string> ChannelTextHeaders(DirectChannelKey key, MeshIdentity me, uint packetId, string channelName) => new()
    {
        [AppHeaders.Kind] = AppHeaders.KindText,
        [AppHeaders.Channel] = key.ChannelId,
        [AppHeaders.Signature] = Convert.ToBase64String(DirectChannelKeys.SignText(key, me.PublicKey, packetId, channelName)),
    };

    /// <summary>
    /// The headers of a PKI packet: <c>app-to</c>, the recipient's public key, on every one; <c>app-kind</c> too when it is a text
    /// (a reaction, an acknowledgment and a shared position are not).
    /// </summary>
    public static IReadOnlyDictionary<string, string> PkiHeaders(byte[] recipientPublicKey, bool text)
    {
        var headers = new Dictionary<string, string> { [AppHeaders.To] = Convert.ToHexStringLower(recipientPublicKey) };
        if (text) headers[AppHeaders.Kind] = AppHeaders.KindText;
        return headers;
    }

    /// <summary>
    /// Builds a PKI (X25519/AES-CCM) direct message to <paramref name="to"/>.
    /// <paramref name="wantAck"/> asks the recipient's radio for an acknowledgment: set on our texts and pins only, never on an answer.
    /// <paramref name="text"/>: it is a text, so it also carries <c>app-kind</c> (<see cref="PkiHeaders"/>).
    /// </summary>
    public static MeshPublish BuildPkiPacket(string region, MeshIdentity me, uint to, byte[] recipientPublicKey, Data data, uint? packetId = null, uint hopLimit = DefaultHopLimit, bool wantAck = false,
        bool text = false)
    {
        ArgumentNullException.ThrowIfNull(me);
        ArgumentNullException.ThrowIfNull(recipientPublicKey);
        ArgumentNullException.ThrowIfNull(data);
        if (to == BroadcastAddress) throw new ArgumentException("PKI packets must be addressed to a single node.", nameof(to));

        var id = packetId ?? MeshCrypto.NewPacketId();
        var packet = NewPacket(me.NodeNum, to, id, hopLimit);
        packet.Channel = 0;
        packet.WantAck = wantAck;
        packet.PkiEncrypted = true;
        packet.PublicKey = ByteString.CopyFrom(me.PublicKey);

        PrepareData(data);
        packet.Encrypted = ByteString.CopyFrom(MeshCrypto.EncryptPki(me.PrivateKey, recipientPublicKey, data.ToByteArray(), id, me.NodeNum));

        return Wrap(EnvelopeTopic(region, PkiChannelId, me.NodeNum), packet, PkiChannelId, me.NodeNum, PkiHeaders(recipientPublicKey, text));
    }

    /// <summary>
    /// Parses a <c>ServiceEnvelope</c> and decrypts it if possible.
    /// A plaintext packet is read only for a channel held without a key (and never as a direct message).
    /// Channel packets are tried against every channel whose hash matches; PKI packets addressed to
    /// <paramref name="me"/> are decrypted with the sender key from <paramref name="publicKeyLookup"/>, never the one in the packet.
    /// Returns null when the bytes are not a valid envelope with a packet.
    /// </summary>
    public static DecodedMeshPacket? TryDecode(
        ReadOnlySpan<byte> payload,
        IReadOnlyList<MeshChannel> channels,
        MeshIdentity? me = null,
        Func<uint, byte[]?>? publicKeyLookup = null)
    {
        ServiceEnvelope envelope;
        try
        {
            envelope = ServiceEnvelope.Parser.ParseFrom(payload);
        }
        catch (InvalidProtocolBufferException)
        {
            return null;
        }

        var packet = envelope.Packet;
        if (packet is null) return null;

        if (packet.PayloadVariantCase == MeshPacket.PayloadVariantOneofCase.Decoded)
        {
            // Anyone who can publish to the topic can write plaintext. It counts only on a channel we hold without a key,
            // where nothing could be proven anyway, and never as a direct message.
            // The gateway puts its slot index in packet.Channel, not the hash (firmware MQTT.cpp: p->channel = ch.index), so the
            // channel is found by the envelope's channel_id name, as a radio does (channels.getByName).
            var open = channels.FirstOrDefault(c => c.Key.Length == 0 && c.Name == envelope.ChannelId);
            var directText = packet.Decoded.Portnum == PortNum.TextMessageApp && packet.To != BroadcastAddress;
            return new DecodedMeshPacket(envelope, packet, open is null || directText ? null : packet.Decoded,
                open?.Name ?? envelope.ChannelId, false);
        }

        if (packet.PayloadVariantCase != MeshPacket.PayloadVariantOneofCase.Encrypted)
            return new DecodedMeshPacket(envelope, packet, null, envelope.ChannelId, false);

        var cipher = packet.Encrypted.ToByteArray();
        var isPki = packet.PkiEncrypted || (packet.Channel == 0 && envelope.ChannelId == PkiChannelId);

        if (isPki)
        {
            if (me is not null && packet.To == me.NodeNum)
            {
                // Only a key we already learned from the sender's NODEINFO, as the firmware does: the key carried in
                // the packet is chosen by whoever sent it, so trusting it would let anyone forge a DM "from" any node.
                var senderKey = publicKeyLookup?.Invoke(packet.From);
                if (senderKey is not null)
                {
                    var plain = MeshCrypto.DecryptPki(me.PrivateKey, senderKey, cipher, packet.Id, packet.From);
                    if (plain is not null && TryParseData(plain, out var pkiData))
                        return new DecodedMeshPacket(envelope, packet, pkiData, PkiChannelId, true);
                }
            }
            else if (me is not null && packet.From == me.NodeNum && publicKeyLookup?.Invoke(packet.To) is { } recipientKey)
            {
                // A DM we sent (e.g. replayed history): X25519 is symmetric, so our private key plus the recipient's
                // public key gives the same shared key.
                var plain = MeshCrypto.DecryptPki(me.PrivateKey, recipientKey, cipher, packet.Id, packet.From);
                if (plain is not null && TryParseData(plain, out var pkiData))
                    return new DecodedMeshPacket(envelope, packet, pkiData, PkiChannelId, true);
            }
            return new DecodedMeshPacket(envelope, packet, null, PkiChannelId, true);
        }

        // The hash is one byte, so two channels may have the same, and with one key (the public default) both read the packet. The one that the
        // envelope names goes first; a radio, which hears no name, takes the first it has.
        var candidates = channels.Where(c => c.Hash == packet.Channel).OrderByDescending(c => c.Name == envelope.ChannelId).ToArray();
        foreach (var channel in candidates)
        {
            if (channel.Key.Length == 0) continue;
            var plain = MeshCrypto.TransformChannel(cipher, channel.Key, packet.From, packet.Id);
            if (!TryParseData(plain, out var data) || data.Portnum == PortNum.UnknownApp) continue;
            // AES-CTR has no check of its own: with another group's key (the same channel name and hash) two bytes can parse
            // as a text with nothing in it. Nobody sends an empty text, so it is the wrong key: try the next channel.
            if (data.Portnum == PortNum.TextMessageApp && data.Payload.IsEmpty) continue;
            return new DecodedMeshPacket(envelope, packet, data, channel.Name, false);
        }

        // A channel held without a key: a radio sends the Data bytes as they are in the encrypted field, with the hash xor(name).
        // Tried after the keyed channels, so a keyed channel with the same hash wins; the bytes must parse as a Data with a port.
        foreach (var channel in candidates)
        {
            if (channel.Key.Length != 0) continue;
            if (!TryParseData(cipher, out var data) || data.Portnum == PortNum.UnknownApp) continue;
            // Anyone can write these bytes: never as a direct message text, as with the decoded form.
            if (data.Portnum == PortNum.TextMessageApp && packet.To != BroadcastAddress) continue;
            return new DecodedMeshPacket(envelope, packet, data, channel.Name, false);
        }

        return new DecodedMeshPacket(envelope, packet, null, envelope.ChannelId, false);
    }

    /// <summary>
    /// TEXT_MESSAGE_APP. <paramref name="replyId"/> names the message it answers; with <paramref name="emoji"/> it is a reaction to
    /// it (the text is the emoji), as the Meshtastic apps send one (<c>Data.emoji = 1</c>, <c>Data.reply_id</c>).
    /// </summary>
    public static Data TextData(string text, uint replyId = 0, bool emoji = false) => new()
    {
        Portnum = PortNum.TextMessageApp,
        Payload = ByteString.CopyFromUtf8(text),
        ReplyId = replyId,
        Emoji = emoji ? 1u : 0u,
    };

    /// <summary>Meshtastic's test for a reaction (Meshtastic-Android's <c>isReaction</c>): a text with the emoji flag that names a message.</summary>
    public static bool IsReaction(Data data) => data.Portnum == PortNum.TextMessageApp && data.ReplyId != 0 && data.Emoji != 0;

    /// <summary>
    /// POSITION_APP payload from decimal degrees (stored as degrees * 1e7). With <paramref name="precisionBits"/> below 32
    /// the coordinates are rounded to that many bits, centred in their cell, as Meshtastic firmware does, and
    /// <c>precision_bits</c> is set (32 = full precision).
    /// </summary>
    /// <param name="requestId">Set on a reply: the packet id of the request it answers (<c>Data.request_id</c>).</param>
    public static Data PositionData(double latitude, double longitude, int? altitudeMeters = null, DateTimeOffset? time = null, int precisionBits = 32, uint requestId = 0)
    {
        var pos = new Position
        {
            LatitudeI = PositionPrecision.Truncate((int)Math.Round(latitude * 1e7), precisionBits),
            LongitudeI = PositionPrecision.Truncate((int)Math.Round(longitude * 1e7), precisionBits),
            PrecisionBits = (uint)Math.Clamp(precisionBits, 0, 32),
            Time = (uint)(time ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds(),
            LocationSource = Position.Types.LocSource.LocExternal,
        };
        if (altitudeMeters.HasValue) pos.Altitude = altitudeMeters.Value;
        return new Data { Portnum = PortNum.PositionApp, Payload = pos.ToByteString(), RequestId = requestId };
    }

    /// <summary>
    /// POSITION_APP request (<c>want_response</c>), as Android's request position sends it: with our position (rounded as
    /// <see cref="PositionData"/> does) or, when <paramref name="position"/> is null, only the time.
    /// </summary>
    public static Data PositionRequestData(DateTimeOffset time, (double Latitude, double Longitude, int? AltitudeMeters)? position = null, int precisionBits = 32)
    {
        var data = position is { } p
            ? PositionData(p.Latitude, p.Longitude, p.AltitudeMeters, time, precisionBits)
            : new Data { Portnum = PortNum.PositionApp, Payload = new Position { Time = (uint)time.ToUnixTimeSeconds() }.ToByteString() };
        data.WantResponse = true;
        return data;
    }

    /// <summary>ROUTING_APP "received, no error": the acknowledgment of packet <paramref name="requestId"/> (firmware: <c>allocAckNak</c>).</summary>
    public static Data AckData(uint requestId) => new()
    {
        Portnum = PortNum.RoutingApp,
        RequestId = requestId,
        Payload = new Routing { ErrorReason = Routing.Types.Error.None }.ToByteString(),
    };

    /// <summary>
    /// The hops an answer to <paramref name="packet"/> needs: those it took plus two, as the way back may differ, so it costs
    /// no more airtime than it must (firmware: <c>getHopLimitForResponse</c>). Our default when they are not known.
    /// </summary>
    public static uint ResponseHopLimit(MeshPacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        if (packet.HopStart == 0 || packet.HopStart < packet.HopLimit || packet.HopStart > 7) return DefaultHopLimit;
        var used = packet.HopStart - packet.HopLimit;
        return used > DefaultHopLimit ? used : Math.Min(used + 2, DefaultHopLimit);
    }

    /// <summary>WAYPOINT_APP payload.</summary>
    public static Data WaypointData(Waypoint waypoint) => new()
    {
        Portnum = PortNum.WaypointApp,
        Payload = (waypoint ?? throw new ArgumentNullException(nameof(waypoint))).ToByteString(),
    };

    /// <summary>NODEINFO_APP payload announcing our names and public key (lets nodes DM us).</summary>
    /// <param name="requestId">Set on the answer to a NodeInfo request: the request's packet id.</param>
    public static Data NodeInfoData(MeshIdentity me, bool wantResponse = false, uint requestId = 0) => new()
    {
        Portnum = PortNum.NodeinfoApp,
        WantResponse = wantResponse,
        RequestId = requestId,
        Payload = new User
        {
            Id = me.UserId,
            LongName = me.LongName,
            ShortName = me.ShortName,
            HwModel = HardwareModel.Portduino,
            Role = Config.Types.DeviceConfig.Types.Role.ClientMute, // a browser never rebroadcasts
            PublicKey = ByteString.CopyFrom(me.PublicKey),
        }.ToByteString(),
    };

    private static MeshPacket NewPacket(uint from, uint to, uint id, uint hopLimit) => new()
    {
        From = from,
        To = to,
        Id = id,
        HopLimit = hopLimit,
        HopStart = hopLimit,
    };

    private static void PrepareData(Data data) => data.Bitfield |= BitfieldOkToMqtt;

    private static MeshPublish Wrap(string topic, MeshPacket packet, string channelId, uint gatewayNode, IReadOnlyDictionary<string, string> headers)
    {
        var envelope = new ServiceEnvelope
        {
            Packet = packet,
            ChannelId = channelId,
            GatewayId = FormatNodeId(gatewayNode),
        };
        return new MeshPublish(topic, envelope.ToByteArray(), packet, headers);
    }

    private static bool TryParseData(byte[] bytes, out Data data)
    {
        try
        {
            data = Data.Parser.ParseFrom(bytes);
            return true;
        }
        catch (InvalidProtocolBufferException)
        {
            data = null!;
            return false;
        }
    }
}
