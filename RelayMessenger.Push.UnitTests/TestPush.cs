using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Meshtastic.Protobufs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Org.BouncyCastle.Math.EC.Rfc7748;
using RelayMessenger.Shared;

namespace RelayMessenger.Push.UnitTests;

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

/// <summary>A test directory with an <c>appsettings.Local.json</c>.</summary>
internal sealed class TestDirectory : IDisposable
{
    public const string Origin = "https://app.example.com";
    public const string ApiKey = "medium-fast-api-key-0001";
    public const string HikingApiKey = "hiking-api-key-000000002";
    public const string HikingPsk = "7Hq2m9pL0aVtXz3cYr8JbWnDfE5uKgSi1OeUhB4yTvQ=";

    public string Path { get; } = Directory.CreateTempSubdirectory("push-test-").FullName;
    public string LocalFile => System.IO.Path.Combine(Path, PushConfig.LocalFileName);
    public string SubscriptionFile => System.IO.Path.Combine(Path, "subscriptions.json");

    /// <summary>A complete, valid local config for two channels.</summary>
    public static string Json(string relayUrl, string apiKey = ApiKey) => JsonSerializer.Serialize(new
    {
        Push = new
        {
            Relay = new { Url = relayUrl, Region = "US" },
            AllowedOrigins = new[] { Origin },
            VapidSubject = "mailto:test@example.com",
            Vapid = new { PrivateKey = Vapid.GeneratePrivateKey() },
            Channels = new[]
            {
                new { Name = "MediumFast", Psk = "AQ==", ApiKey = apiKey },
                new { Name = "Hiking", Psk = HikingPsk, ApiKey = HikingApiKey },
            },
        },
    });

    public IConfiguration Configuration(params (string Key, string? Value)[] overrides) => new ConfigurationBuilder()
        .AddJsonFile(LocalFile, optional: true, reloadOnChange: false)
        .AddInMemoryCollection(overrides.Select(o => new KeyValuePair<string, string?>(o.Key, o.Value)))
        .Build();

    public void Dispose()
    {
        try { Directory.Delete(Path, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>The whole service on a free loopback port, with a fake push service behind it.</summary>
internal sealed class TestPush : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly TestDirectory _dir;

    private TestPush(WebApplication app, TestDirectory dir, FakePushService pushes, LogCapture logs)
    {
        _app = app;
        _dir = dir;
        Pushes = pushes;
        Logs = logs;
        Http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
    }

    public HttpClient Http { get; }
    public FakePushService Pushes { get; }
    public LogCapture Logs { get; }
    public SubscriptionStore Store => (SubscriptionStore)_app.Services.GetService(typeof(SubscriptionStore))!;

    /// <param name="relayUrl">The default is a port nothing listens on: the API works without the relay.</param>
    /// <param name="seed">Run on the test directory before the service starts, after the config is written.</param>
    public static async Task<TestPush> StartAsync(string relayUrl = "ws://127.0.0.1:1/msh", TimeProvider? time = null,
        Action<TestDirectory>? seed = null)
    {
        var dir = new TestDirectory();
        File.WriteAllText(dir.LocalFile, TestDirectory.Json(relayUrl));
        seed?.Invoke(dir);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = dir.Path, EnvironmentName = "Production" });
        builder.Configuration.AddJsonFile(dir.LocalFile, optional: false, reloadOnChange: false);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var logs = new LogCapture();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        var pushes = new FakePushService();
        var app = PushApp.Create(builder, pushes, time);
        await app.StartAsync();
        return new TestPush(app, dir, pushes, logs);
    }

    public async Task<PushChallengeResponse> ChallengeAsync() => (await Http.GetFromJsonAsync<PushChallengeResponse>("/challenge"))!;

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        _dir.Dispose();
    }
}

/// <summary>A browser: its Meshtastic X25519 identity and one Web Push subscription.</summary>
internal sealed class TestBrowser
{
    private readonly ECDiffieHellman _subscription = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _auth = RandomNumberGenerator.GetBytes(16);

    public TestBrowser(string endpoint = "https://fcm.googleapis.com/fcm/send/browser-1")
    {
        Endpoint = endpoint;
        PrivateKey = RandomNumberGenerator.GetBytes(32);
        PublicKey = new byte[32];
        X25519.GeneratePublicKey(PrivateKey, 0, PublicKey, 0);
    }

    private TestBrowser(TestBrowser identity, string endpoint) : this(endpoint)
    {
        PrivateKey = identity.PrivateKey;
        PublicKey = identity.PublicKey;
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

    public string Answer(PushChallengeResponse challenge)
        => Convert.ToBase64String(RelayIdentityProof.Answer(PrivateKey, Convert.FromBase64String(challenge.Challenge), challenge.Id)!);

    public static PushChannelProof Channel(PushChallengeResponse challenge, string name = "MediumFast", string psk = "AQ==", string apiKey = TestDirectory.ApiKey)
        => new(name, Convert.ToBase64String(PushProof.Compute(MeshChannelKey.From(name, psk)!.Key, Convert.FromBase64String(challenge.Challenge), name)), apiKey);

    public static PushChannelProof Hiking(PushChallengeResponse challenge) => Channel(challenge, "Hiking", TestDirectory.HikingPsk, TestDirectory.HikingApiKey);

    public async Task<HttpResponseMessage> SubscribeAsync(TestPush push, params Func<PushChallengeResponse, PushChannelProof>[] channels)
    {
        var c = await push.ChallengeAsync();
        return await push.Http.PostAsJsonAsync("/subscribe",
            new PushSubscribeRequest(Key, c.Id, Answer(c), Endpoint, P256dh, Auth, channels.Select(f => f(c)).ToArray()));
    }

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

/// <summary>What a gateway uploads.</summary>
internal static class Mesh
{
    public const uint Sender = 0x0BADCAFE;
    public static readonly MeshChannelKey MediumFast = MeshChannelKey.From("MediumFast", "AQ==")!;

    public static byte[] Envelope(uint id = 1, uint from = Sender, uint to = MeshNodeNumber.Broadcast, PortNum port = PortNum.TextMessageApp,
        string text = "secret words", bool wantResponse = false, bool encrypted = true, MeshChannelKey? key = null, uint emoji = 0)
    {
        key ??= MediumFast;
        var data = new Data { Portnum = port, Payload = ByteString.CopyFromUtf8(text), WantResponse = wantResponse, Emoji = emoji };
        var packet = new MeshPacket { From = from, To = to, Id = id, Channel = key.Hash };
        if (encrypted) packet.Encrypted = ByteString.CopyFrom(key.Transform(data.ToByteArray(), from, id));
        else packet.Decoded = data;
        return new ServiceEnvelope { Packet = packet, ChannelId = key.Name, GatewayId = "!0000aaaa" }.ToByteArray();
    }

    public static string Topic(string channel = "MediumFast") => $"msh/US/2/e/{channel}/!0000aaaa";
}
