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
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Push.Services;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.UnitTests;

internal sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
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

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.Concat(request.Content!.Headers).ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        Requests.Enqueue(new Request(request.RequestUri!, headers, await request.Content.ReadAsByteArrayAsync(cancellationToken)));
        return new HttpResponseMessage(Status);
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

    private TestBrowser(TestBrowser identity, string endpoint) : this(identity.PrivateKey, endpoint)
    {
    }

    /// <summary>The same identity on another device.</summary>
    public TestBrowser WithEndpoint(string endpoint) => new(this, endpoint);

    public string Endpoint { get; }
    public byte[] PrivateKey { get; }
    public byte[] PublicKey { get; }
    public string Key => Convert.ToBase64String(PublicKey);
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

/// <summary>A channel as the tests use it: a name, the PSK as written, and its expanded key and ids.</summary>
internal sealed record TestChannel(string Name, byte[] Psk)
{
    public static readonly TestChannel MediumFast = new("MediumFast", [1]);                       // default key: trusted-only
    public static readonly TestChannel Hiking = new("Hiking", Convert.FromBase64String("7Hq2m9pL0aVtXz3cYr8JbWnDfE5uKgSi1OeUhB4yTvQ="));
    public static readonly TestChannel Open = new("Open", [0]);                                   // no encryption

    public byte[] Expanded => MeshChannelKey.Expand(Psk)!;
    public MeshChannelKey Key => MeshChannelKey.FromExpanded(Name, Expanded)!;
    public KeyedConversationId Id => KeyedConversationId.ForChannel(Name, Expanded);
    public string IdText => Id.ToString();
}

/// <summary>What a gateway uploads.</summary>
internal static class Mesh
{
    public const uint Sender = 0x0BADCAFE;

    public static byte[] Envelope(TestChannel channel, uint id = 1, uint from = Sender, uint to = MeshNodeNumber.Broadcast, PortNum port = PortNum.TextMessageApp,
        string text = "secret words", bool wantResponse = false, bool encrypted = true, uint emoji = 0, MeshChannelKey? key = null, uint replyId = 0)
    {
        key ??= channel.Key;
        var data = new Data { Portnum = port, Payload = ByteString.CopyFromUtf8(text), WantResponse = wantResponse, Emoji = emoji, ReplyId = replyId };
        var packet = new MeshPacket { From = from, To = to, Id = id, Channel = key.Hash };
        if (encrypted) packet.Encrypted = ByteString.CopyFrom(key.Transform(data.ToByteArray(), from, id));
        else packet.Decoded = data;
        return new ServiceEnvelope { Packet = packet, ChannelId = channel.Name, GatewayId = "!0000aaaa" }.ToByteArray();
    }

    /// <summary>A PKI direct message as a radio relays it: only the outer packet is readable.</summary>
    public static byte[] Pki(uint from, uint to, uint id = 1, bool encrypted = true)
    {
        var packet = new MeshPacket { From = from, To = to, Id = id, PkiEncrypted = true };
        if (encrypted) packet.Encrypted = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(40));
        else packet.Decoded = new Data { Portnum = PortNum.TextMessageApp, Payload = ByteString.CopyFromUtf8("plain") };
        return new ServiceEnvelope { Packet = packet, ChannelId = "PKI", GatewayId = "!0000aaaa" }.ToByteArray();
    }

    /// <summary>A Direct message: sealed bytes Push never reads (only the id, in the clear), on its <c>web/</c> topic.</summary>
    public static RelayPacket Web(string kind, TestBrowser to, TestBrowser from, uint id = 1, string? source = RelayProperties.SourceWebProven, string? key = "from")
    {
        var payload = new byte[60];
        payload[0] = WebMessage.Version;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(1), id);
        return Packet(WebTopic.Build(kind, to.PublicKey, from.PublicKey).Topic, payload, source, key == "from" ? from.Key : key);
    }

    public static string Topic(string channel) => $"msh/US/2/e/{channel}/!0000aaaa";

    public static RelayPacket Packet(string topic, byte[] payload, string? source = RelayProperties.SourceRadio, string? key = null)
    {
        var properties = new Dictionary<string, string>();
        if (source is not null) properties[RelayProperties.Source] = source;
        if (key is not null) properties[RelayProperties.Key] = key;
        return new RelayPacket(topic, payload, properties, DateTimeOffset.UnixEpoch);
    }

    public static RelayPacket Text(TestChannel channel, uint id = 1, uint from = Sender, uint to = MeshNodeNumber.Broadcast, string? topic = null, bool encrypted = true,
        string text = "secret words", PortNum port = PortNum.TextMessageApp, MeshChannelKey? key = null, bool wantResponse = false, uint emoji = 0, uint replyId = 0)
        => Packet(topic ?? Topic(channel.Name), Envelope(channel, id, from, to, port, text, wantResponse, encrypted, emoji, key, replyId));

    public static RelayPacket Dm(uint from, uint to, uint id = 1, string? source = RelayProperties.SourceRadio, string? key = null)
        => Packet(Topic("PKI"), Pki(from, to, id), source, key);
}
