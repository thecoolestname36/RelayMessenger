using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Mvc.Testing;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Relay.UnitTests;

/// <summary>
/// The real relay host on real Kestrel endpoints (random free ports), configured only through <c>Kestrel:Endpoints</c>:
/// proves TLS comes from Kestrel's own configuration (PEM certificate files) with no TLS code of ours.
/// </summary>
public sealed class RelayHostTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "relay-host-" + Guid.NewGuid().ToString("N"));

    public RelayHostTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        return port;
    }

    /// <summary>A self-signed certificate for 127.0.0.1/localhost written as PEM files (what certbot's fullchain.pem / privkey.pem are).</summary>
    private static X509Certificate2 WritePem(string certPath, string keyPath, string name)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback); san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        File.WriteAllText(certPath, cert.ExportCertificatePem());
        File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());
        return X509CertificateLoader.LoadCertificate(cert.Export(X509ContentType.Cert));
    }

    private WebApplicationFactory<Program> Host(Dictionary<string, string?> settings)
    {
        settings["RelayAuth:Device:Username"] = "relay";
        settings["RelayAuth:Device:Password"] = "messenger";
        settings["RelayAuth:Services:0:Username"] = TestRelay.ServiceUser;
        settings["RelayAuth:Services:0:Password"] = TestRelay.ServicePassword;
        settings["RelayAuth:Web:AllowedOrigins:0"] = "*";
        // Whatever the project's appsettings say, only the endpoints given here exist.
        settings["Kestrel:Endpoints:Web:Url"] = settings.GetValueOrDefault("Kestrel:Endpoints:Web:Url") ?? "http://127.0.0.1:" + FreePort();
        settings["Kestrel:Endpoints:Radio:Url"] = settings.GetValueOrDefault("Kestrel:Endpoints:Radio:Url") ?? "http://127.0.0.1:" + FreePort();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => { foreach (var (k, v) in settings) b.UseSetting(k, v); });
        factory.UseKestrel(); // real Kestrel on the configured endpoints instead of the in-memory TestServer
        return factory;
    }

    [Fact]
    public async Task WebEndpoint_Https_WithPemCertificate_AcceptsWssIdentityClient_AsAnonymous()
    {
        var cert = Path.Combine(_dir, "fullchain.pem"); var key = Path.Combine(_dir, "privkey.pem");
        WritePem(cert, key, "web-test");
        var port = FreePort();
        await using var factory = Host(new()
        {
            ["Kestrel:Endpoints:Web:Url"] = $"https://127.0.0.1:{port}",
            ["Kestrel:Endpoints:Web:Certificate:Path"] = cert,
            ["Kestrel:Endpoints:Web:Certificate:KeyPath"] = key,
        });
        factory.StartServer(); // real Kestrel listening on the configured endpoints

        var identity = TestIdentity.Create();
        var builder = new MqttClientOptionsBuilder()
            .WithWebSocketServer(o => o.WithUri($"wss://127.0.0.1:{port}/msh"))
            .WithProtocolVersion(MqttProtocolVersion.V500).WithCleanSession(true)
            .WithTlsOptions(o => o.WithCertificateValidationHandler(_ => true));
        RelayAuthHandler.Apply(builder, identity.PrivateKey, identity.PublicKey, "web-" + Guid.NewGuid().ToString("N"));
        using var client = new MqttClientFactory().CreateMqttClient();
        var ack = await client.ConnectAsync(builder.Build());

        Assert.Equal(MqttClientConnectResultCode.Success, ack.ResultCode);
        await client.DisconnectAsync();
    }

    [Fact]
    public async Task RadioEndpoint_Https_WithPemCertificate_AcceptsMqttOverTlsRadioLogin_AndPublish()
    {
        var cert = Path.Combine(_dir, "fullchain.pem"); var key = Path.Combine(_dir, "privkey.pem");
        WritePem(cert, key, "radio-test");
        var port = FreePort();
        await using var factory = Host(new()
        {
            ["Kestrel:Endpoints:Radio:Url"] = $"https://127.0.0.1:{port}",
            ["Kestrel:Endpoints:Radio:Certificate:Path"] = cert,
            ["Kestrel:Endpoints:Radio:Certificate:KeyPath"] = key,
        });
        factory.StartServer(); // real Kestrel listening on the configured endpoints

        var options = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithProtocolVersion(MqttProtocolVersion.V311)
            .WithCredentials("relay", "messenger").WithTlsOptions(o => o.WithCertificateValidationHandler(_ => true)).Build();
        using var radio = new MqttClientFactory().CreateMqttClient();
        var ack = await radio.ConnectAsync(options);
        Assert.Equal(MqttClientConnectResultCode.Success, ack.ResultCode);
        var publish = await radio.PublishBinaryAsync("msh/US/2/e/LongFast/!12345678", new byte[] { 1, 2, 3 });
        Assert.True(publish.IsSuccess);
        await radio.DisconnectAsync();

        // The radio port is classified from the Radio endpoint: a wrong radio password is refused there.
        var bad = new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithProtocolVersion(MqttProtocolVersion.V311)
            .WithCredentials("relay", "wrong").WithTlsOptions(o => o.WithCertificateValidationHandler(_ => true)).Build();
        using var refused = new MqttClientFactory().CreateMqttClient();
        var refusal = await Record.ExceptionAsync(async () => Assert.NotEqual(MqttClientConnectResultCode.Success, (await refused.ConnectAsync(bad)).ResultCode));
        if (refusal is not null) Assert.IsNotType<Xunit.Sdk.XunitException>(refusal); // refused by exception is fine; an accepted login is not
    }

    [Fact]
    public async Task ServiceAccount_CannotPublish_OnTheRealRadioPortAndTheRealWebSocket()
    {
        var webPort = FreePort();
        var radioPort = FreePort();
        await using var factory = Host(new()
        {
            ["Kestrel:Endpoints:Web:Url"] = $"http://127.0.0.1:{webPort}",
            ["Kestrel:Endpoints:Radio:Url"] = $"http://127.0.0.1:{radioPort}",
        });
        factory.StartServer();

        var received = new List<(string Topic, string? Source)>();
        using var watcher = new MqttClientFactory().CreateMqttClient();
        watcher.ApplicationMessageReceivedAsync += e =>
        {
            lock (received) received.Add((e.ApplicationMessage.Topic, e.ApplicationMessage.UserProperties?.FirstOrDefault(p => p.Name == RelayProperties.Source)?.ReadValueAsString()));
            return Task.CompletedTask;
        };
        await watcher.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", radioPort).WithProtocolVersion(MqttProtocolVersion.V500)
            .WithCredentials("relay", "messenger").Build());
        await watcher.SubscribeAsync("msh/#");

        // The service on the raw radio port, and on the /msh WebSocket (a username there makes it a login, not a browser).
        using var onRadioPort = new MqttClientFactory().CreateMqttClient();
        using var onWebSocket = new MqttClientFactory().CreateMqttClient();
        Assert.Equal(MqttClientConnectResultCode.Success, (await onRadioPort.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", radioPort)
            .WithProtocolVersion(MqttProtocolVersion.V500).WithCredentials(TestRelay.ServiceUser, TestRelay.ServicePassword).Build())).ResultCode);
        Assert.Equal(MqttClientConnectResultCode.Success, (await onWebSocket.ConnectAsync(new MqttClientOptionsBuilder().WithWebSocketServer(o => o.WithUri($"ws://127.0.0.1:{webPort}/msh"))
            .WithProtocolVersion(MqttProtocolVersion.V500).WithCredentials(TestRelay.ServiceUser, TestRelay.ServicePassword).Build())).ResultCode);
        foreach (var service in new[] { onRadioPort, onWebSocket })
            Assert.Equal(MqttClientPublishReasonCode.NotAuthorized,
                (await service.PublishBinaryAsync("msh/US/2/e/LongFast/!gate", TestEnvelope.Build(7, 1), MqttQualityOfServiceLevel.AtLeastOnce)).ReasonCode);

        // A radio's publish after them arrives; theirs never did.
        using var radio = new MqttClientFactory().CreateMqttClient();
        await radio.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", radioPort).WithProtocolVersion(MqttProtocolVersion.V311).WithCredentials("relay", "messenger").Build());
        await radio.PublishBinaryAsync("msh/US/2/e/LongFast/!gate", TestEnvelope.Build(8, 2));
        for (var i = 0; i < 100; i++) { lock (received) if (received.Count > 0) break; await Task.Delay(50); }
        await Task.Delay(200);
        lock (received) Assert.Equal([("msh/US/2/e/LongFast/!gate", (string?)RelayProperties.SourceRadio)], received.ToArray());
    }

    [Theory, InlineData("radio"), InlineData("web")]
    public async Task APacketLongerThanTheLimit_EndsTheConnection_BeforeItIsGathered(string endpoint)
    {
        var (web, radio) = (FreePort(), FreePort());
        await using var factory = Host(new() { ["Kestrel:Endpoints:Web:Url"] = $"http://127.0.0.1:{web}", ["Kestrel:Endpoints:Radio:Url"] = $"http://127.0.0.1:{radio}" });
        factory.StartServer();
        // The start of a 200 MB PUBLISH, before any login, then as much of it as the relay takes.
        byte[] start = [0x30, .. RawMqttClient.VarInt(200_000_000)];
        var sent = 0L;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        async Task Pour(Func<byte[], Task> send) { await send(start); var part = new byte[64 * 1024]; while (sent < 200_000_000) { await send(part); sent += part.Length; } }
        if (endpoint == "radio")
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, radio);
            await Assert.ThrowsAnyAsync<IOException>(() => Pour(b => tcp.GetStream().WriteAsync(b, limit.Token).AsTask()));
        }
        else
        {
            using var socket = new System.Net.WebSockets.ClientWebSocket();
            socket.Options.AddSubProtocol("mqtt");
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{web}/msh"), limit.Token);
            await Assert.ThrowsAnyAsync<Exception>(() => Pour(b => socket.SendAsync(b, System.Net.WebSockets.WebSocketMessageType.Binary, true, limit.Token)));
        }
        Assert.False(limit.IsCancellationRequested);
        Assert.InRange(sent, 0, 20_000_000); // what fits in the sockets' buffers, not the packet
    }

    [Fact]
    public async Task TheMqttEndpoint_IsAWebSocketOnly()
    {
        var web = FreePort();
        await using var factory = Host(new() { ["Kestrel:Endpoints:Web:Url"] = $"http://127.0.0.1:{web}" });
        factory.StartServer();
        using var http = new HttpClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync($"http://127.0.0.1:{web}/msh")).StatusCode);
    }

    [Fact]
    public async Task ServiceAccount_WithTheDeviceLoginsUsername_StopsTheRelayAtStartUp()
    {
        // Run the real entry point (a WebApplicationFactory would swallow a failure after the host is built).
        string[] args =
        [
            $"--Kestrel:Endpoints:Web:Url=http://127.0.0.1:{FreePort()}", $"--Kestrel:Endpoints:Radio:Url=http://127.0.0.1:{FreePort()}",
            "--RelayAuth:Device:Username=relay", "--RelayAuth:Device:Password=messenger",
            "--RelayAuth:Services:0:Username=relay", "--RelayAuth:Services:0:Password=other",
        ];
        var ex = await Record.ExceptionAsync(() => Task.Run(() => Program.Main(args)).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.IsType<InvalidOperationException>(ex);
        Assert.Contains("device login", ex.Message);
    }

    [Theory]
    [InlineData("Web")]
    [InlineData("Radio")]
    public async Task Certificate_ReplacedOnDisk_IsServedToNewHandshakes(string endpoint)
    {
        var cert = Path.Combine(_dir, "fullchain.pem"); var key = Path.Combine(_dir, "privkey.pem");
        var first = WritePem(cert, key, "first");
        var port = FreePort();
        await using var factory = Host(new()
        {
            [$"Kestrel:Endpoints:{endpoint}:Url"] = $"https://127.0.0.1:{port}",
            [$"Kestrel:Endpoints:{endpoint}:Certificate:Path"] = cert,
            [$"Kestrel:Endpoints:{endpoint}:Certificate:KeyPath"] = key,
        });
        factory.StartServer(); // real Kestrel listening on the configured endpoints

        Assert.Equal(first.Thumbprint, (await ServedCertificateAsync(port)).Thumbprint);

        var second = WritePem(cert, key, "second"); // like certbot renewing in place
        // Kestrel stops and starts the endpoint to use the new files: for a moment a connection is refused or cut off.
        string? served = null;
        for (var i = 0; i < 300 && served != second.Thumbprint; i++)
        {
            try { served = (await ServedCertificateAsync(port)).Thumbprint; }
            catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException) { }
            if (served != second.Thumbprint) await Task.Delay(100);
        }
        Assert.Equal(second.Thumbprint, served);
    }

    private static async Task<X509Certificate2> ServedCertificateAsync(int port)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        X509Certificate2? served = null;
        using var ssl = new SslStream(tcp.GetStream(), false, (_, c, _, _) => { served = new X509Certificate2(c!); return true; });
        await ssl.AuthenticateAsClientAsync("127.0.0.1");
        return served!;
    }
}
