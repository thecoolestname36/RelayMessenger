using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MQTTnet;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using MQTTnet.Server;
using MQTTnet.Server.EnhancedAuthentication;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.UnitTests;

/// <summary>What the broker saw in one CONNECT.</summary>
internal sealed record Connect(string ClientId, string? UserName, string? PublicKey, string? AuthMethod, ushort KeepAlive, bool CleanSession);

/// <summary>
/// An in-process MQTT broker on a free loopback TCP port with the bits the relay adds that Common depends on: the check of the key
/// (<see cref="Key"/>) and the CONNACK <c>server-time-ms</c>. It records every connect, subscription and publish.
/// </summary>
internal sealed class TestBroker : IAsyncDisposable
{
    public static readonly RelayKey Key = RelayKey.FromPrivate(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    private TestBroker() { }

    public int Port { get; private set; }
    public string Url => $"mqtt://127.0.0.1:{Port}";
    public MqttServer Server { get; private set; } = null!;
    public long ServerTimeMs { get; set; } = 1_700_000_000_000;
    public ConcurrentQueue<Connect> Connects { get; } = new();
    public ConcurrentQueue<(string ClientId, string Filter)> Subscriptions { get; } = new();
    public ConcurrentQueue<(string? ClientId, string Topic)> Publishes { get; } = new();

    public static async Task<TestBroker> StartAsync(int port = 0)
    {
        var broker = new TestBroker { Port = port == 0 ? FreePort() : port };
        broker.Server = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointPort(broker.Port).Build());
        broker.Server.ValidatingConnectionAsync += async e =>
        {
            broker.Connects.Enqueue(new Connect(e.ClientId, e.UserName, Convert.ToBase64String(e.AuthenticationData ?? []), e.AuthenticationMethod, e.KeepAlivePeriod ?? 0, true));
            var (oneTime, challenge) = RelayIdentityProof.CreateChallenge();
            var answer = await e.ExchangeEnhancedAuthenticationAsync(new ExchangeEnhancedAuthenticationOptions { AuthenticationData = challenge }, e.CancellationToken);
            if (!RelayIdentityProof.Verify(RelayIdentityProof.LoginTo.RelayAsServices, oneTime, Key.PublicKey, challenge, e.ClientId, answer.AuthenticationData ?? []))
            {
                e.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
                return;
            }
            e.ResponseUserProperties ??= [];
            e.ResponseUserProperties.Add(new MqttUserProperty(RelayProperties.ServerTime, System.Text.Encoding.UTF8.GetBytes(broker.ServerTimeMs.ToString())));
        };
        broker.Server.InterceptingSubscriptionAsync += e => { broker.Subscriptions.Enqueue((e.ClientId, e.TopicFilter.Topic)); return Task.CompletedTask; };
        broker.Server.InterceptingPublishAsync += e => { broker.Publishes.Enqueue((e.ClientId, e.ApplicationMessage.Topic)); return Task.CompletedTask; };
        await broker.Server.StartAsync();
        return broker;
    }

    /// <summary>The relay stamping a publish: user properties are set by the broker, as the relay does.</summary>
    public Task InjectAsync(string topic, byte[] payload, params (string Name, string Value)[] properties)
    {
        var builder = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload);
        foreach (var (name, value) in properties) builder.WithUserProperty(name, System.Text.Encoding.UTF8.GetBytes(value));
        return Server.InjectApplicationMessage(new InjectedMqttApplicationMessage(builder.Build()));
    }

    public Task DisconnectAsync(string clientId) => Server.DisconnectClientAsync(clientId, new());

    public async Task StopAsync() => await Server.StopAsync();

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        try { await Server.StopAsync(); }
        catch (Exception) { /* already stopped */ }
        Server.Dispose();
    }
}
