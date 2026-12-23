using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Meshtastic.Protobufs;
using Microsoft.Extensions.Logging;
using Org.BouncyCastle.Math.EC.Rfc7748;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.UnitTests;

internal sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
    public override long GetTimestamp() => Now.UtcTicks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
}

internal sealed class LogCapture : ILoggerProvider, ILogger
{
    public ConcurrentQueue<string> Messages { get; } = new();
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Messages.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
    public void Dispose() { }
}

/// <summary>Stands in for the browser vendors' push services: records each request and answers <see cref="Status"/>.</summary>
internal sealed class FakePushService : HttpMessageHandler
{
    public sealed record Request(Uri Uri, Dictionary<string, string> Headers, byte[] Body);

    public ConcurrentQueue<Request> Requests { get; } = new();
    public HttpStatusCode Status { get; set; } = HttpStatusCode.Created;
    public TimeSpan? RetryAfter { get; set; }
    public Exception? Fails { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.Concat(request.Content!.Headers).ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        Requests.Enqueue(new Request(request.RequestUri!, headers, await request.Content.ReadAsByteArrayAsync(cancellationToken)));
        if (Fails is not null) throw Fails;
        var response = new HttpResponseMessage(Status);
        if (RetryAfter is { } wait) response.Headers.RetryAfter = new(wait);
        return response;
    }
}

/// <summary>A browser: its Meshtastic X25519 identity and one Web Push subscription.</summary>
internal sealed class TestBrowser
{
    private readonly ECDiffieHellman _subscription = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _auth = RandomNumberGenerator.GetBytes(16);

    public TestBrowser(string endpoint = "https://fcm.googleapis.com/fcm/send/browser-1") : this(RandomNumberGenerator.GetBytes(32), endpoint)
    {
    }

    /// <summary>A browser with a chosen identity (two keys with one node number are pinned in the relay's tests).</summary>
    public TestBrowser(byte[] privateKey, string endpoint)
    {
        Endpoint = endpoint;
        PrivateKey = privateKey;
        PublicKey = new byte[32];
        X25519.GeneratePublicKey(PrivateKey, 0, PublicKey, 0);
    }

    /// <summary>Two keys with one node number (the relay's tests pin the same ones).</summary>
    public static TestBrowser SameNodeOne(string endpoint) => new(Convert.FromHexString("780a41c347baaec0561cd66f317f20e2a7c66d5b5bf19dc8b853048594e91575"), endpoint);

    public static TestBrowser SameNodeTwo(string endpoint) => new(Convert.FromHexString("98879972d26e005c16d28548f9452bd25bdb57f60e3a3969c4c78969620c6570"), endpoint);

    private TestBrowser(TestBrowser identity, string endpoint) : this(identity.PrivateKey, endpoint)
    {
    }

    /// <summary>The same identity on another device.</summary>
    public TestBrowser WithEndpoint(string endpoint) => new(this, endpoint);

    public string Endpoint { get; }
    public byte[] PrivateKey { get; }
    public byte[] PublicKey { get; }
    public string Key => Convert.ToBase64String(PublicKey);
    public string Hex => Convert.ToHexStringLower(PublicKey);
    public uint Node => MeshNodeNumber.FromPublicKey(PublicKey);
    public string Auth => Base64Url.EncodeToString(_auth);

    private byte[] PublicPoint
    {
        get { var q = _subscription.ExportParameters(false).Q; return [0x04, .. q.X!, .. q.Y!]; }
    }

    public string P256dh => Base64Url.EncodeToString(PublicPoint);

    /// <summary>What the service worker would read from a push body (the receiving side of RFC 8291).</summary>
    public byte[] Decrypt(byte[] body)
    {
        var salt = body[..16];
        Assert.Equal(4096u, BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(16)));
        var sender = body[21..(21 + body[20])];
        var record = body[(21 + body[20])..];
        using var senderKey = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = sender[1..33], Y = sender[33..] } });
        var prk = _subscription.DeriveKeyFromHmac(senderKey.PublicKey, HashAlgorithmName.SHA256, _auth);
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, [.. Encoding.ASCII.GetBytes("WebPush: info\0"), .. PublicPoint, .. sender]);
        var cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));
        var plain = new byte[record.Length - 16];
        using var aes = new AesGcm(cek, 16);
        aes.Decrypt(nonce, record.AsSpan(0, plain.Length), record.AsSpan(plain.Length), plain);
        Assert.Equal(2, plain[^1]);
        return plain[..^1];
    }
}

/// <summary>A channel as the tests use it: a name and the expanded PSK the web app makes its <c>web/</c> keys from (empty: keyless).</summary>
internal sealed record TestChannel(string Name, byte[] Expanded)
{
    public static readonly TestChannel MediumFast = new("MediumFast", Convert.FromHexString("d4f1bb3a20290759f0bcffabcf4e6901")); // the default key: public
    public static readonly TestChannel Hiking = new("Hiking", Convert.FromHexString("000102030405060708090a0b0c0d0e0f"));
    public static readonly TestChannel Other = new("Other", Convert.FromHexString("0f0e0d0c0b0a09080706050403020100"));
    public static readonly TestChannel Open = new("Open", []);                                                                       // no encryption

    public DirectChannelKey Keys => DirectChannelKeys.Derive(Name, Expanded);
    public string ChannelId => Keys.ChannelId;
    public KeyedConversationId Id => KeyedConversationId.DirectChannel(ChannelId);
    public string IdText => Id.ToString();

    /// <summary>The firmware's channel hash, as it stands in a mesh packet.</summary>
    public byte Hash => (byte)Encoding.UTF8.GetBytes(Name).Concat(Expanded).Aggregate(0, (hash, b) => hash ^ b);

    /// <summary>The member certificate a web app shows for <paramref name="who"/>, as a request entry.</summary>
    public ConversationProof Proof(TestBrowser who)
        => new(IdText, Convert.ToBase64String(DirectChannelKeys.SignMember(Keys, who.PublicKey)));
}

/// <summary>What a web app uploads, and what a radio uploads.</summary>
internal static class Mesh
{
    public static byte[] Envelope(string channelName, byte hash, uint from, uint to, uint id)
    {
        var packet = new MeshPacket { From = from, To = to, Id = id, Channel = hash, Encrypted = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(40)) };
        return new ServiceEnvelope { Packet = packet, ChannelId = channelName, GatewayId = "!0000aaaa" }.ToByteArray();
    }

    /// <summary>A message between two people: sealed bytes Push never reads (only the id, in the clear), on its <c>web/</c> topic.</summary>
    public static RelayPacket Web(string kind, TestBrowser to, TestBrowser from, uint id = 1, string? source = RelayProperties.SourceWebProven, string? key = "from")
        => Sealed(WebTopic.ForMessage(kind, to.PublicKey, from.PublicKey), id, source, key == "from" ? from.Key : key);

    /// <summary>The same in a Direct channel.</summary>
    public static RelayPacket ChannelWeb(string kind, TestChannel channel, TestBrowser from, uint id = 1, string? source = RelayProperties.SourceWebProven,
        string? key = "from")
        => Sealed(WebTopic.ForChannel(kind, channel.ChannelId, from.PublicKey), id, source, key == "from" ? from.Key : key);

    private static RelayPacket Sealed(WebTopic topic, uint id, string? source, string? key)
    {
        var payload = new byte[60];
        payload[0] = WebMessage.Version;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(1), id);
        return Packet(topic.Topic, payload, source, key);
    }

    public static string Topic(string channel) => $"msh/US/2/e/{channel}/!0000aaaa";

    public static RelayPacket Packet(string topic, byte[] payload, string? source = RelayProperties.SourceWebProven, string? key = null,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        var properties = new Dictionary<string, string>(headers ?? new Dictionary<string, string>());
        if (source is not null) properties[RelayProperties.Source] = source;
        if (key is not null) properties[RelayProperties.Key] = key;
        return new RelayPacket(topic, payload, properties);
    }

    /// <summary>The headers of a signed channel text: kind, the channel id and the signature for (sender, id, name).</summary>
    public static Dictionary<string, string> TextHeaders(TestChannel channel, TestBrowser sender, uint id)
        => new()
        {
            [AppHeaders.Kind] = AppHeaders.KindText,
            [AppHeaders.Channel] = channel.ChannelId,
            [AppHeaders.Signature] = Convert.ToBase64String(DirectChannelKeys.SignText(channel.Keys, sender.PublicKey, id, channel.Name)),
        };

    /// <summary>A channel text as a proven web app sends it: the packet's <c>from</c> is its node, with the app headers.</summary>
    public static RelayPacket Text(TestChannel channel, TestBrowser sender, uint id = 1, string? topic = null, uint to = MeshNodeNumber.Broadcast,
        string? source = RelayProperties.SourceWebProven, Dictionary<string, string>? headers = null)
        => Packet(topic ?? Topic(channel.Name), Envelope(channel.Name, channel.Hash, sender.Node, to, id), source, sender.Key,
            headers ?? TextHeaders(channel, sender, id));
    /// <summary>A PKI text as a proven web app sends it, with <c>app-kind</c> and <c>app-to</c>.</summary>
    public static RelayPacket Dm(TestBrowser from, TestBrowser to, uint id = 1, string? source = RelayProperties.SourceWebProven, bool kindText = true, bool addressed = true,
        uint? packetTo = null)
    {
        var headers = new Dictionary<string, string>();
        if (kindText) headers[AppHeaders.Kind] = AppHeaders.KindText;
        if (addressed) headers[AppHeaders.To] = Convert.ToHexStringLower(to.PublicKey);
        return Packet(Topic("PKI"), Envelope("PKI", 0, from.Node, packetTo ?? to.Node, id), source, from.Key, headers);
    }
}
