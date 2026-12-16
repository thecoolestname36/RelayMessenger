using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.AspNetCore;
using MQTTnet.Formatter;
using MQTTnet.Server;
using RelayMessenger.Server.Access;
using RelayMessenger.Server.Broker;
using RelayMessenger.Server.History;
using RelayMessenger.Server.Settings;

namespace RelayMessenger.Push.UnitTests;

/// <summary>What the relay saw in one CONNECT.</summary>
internal sealed record Connect(string ClientId, string? UserName, string? AuthMethod, byte[]? AuthData, ushort KeepAlive);

/// <summary>
/// The relay's MQTT side in this process: Kestrel on a free loopback port, the <c>/msh</c> WebSocket, the relay's own guards
/// and history wiring (in Program.cs's order), and a record of what every client did. There is no radio port, so a fake
/// radio is one with the radio login on the WebSocket (as the Meshtastic phone app's proxy is).
/// </summary>
internal sealed class TestRelay : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _dir;

    private TestRelay(WebApplication app, string dir) { _app = app; _dir = dir; }

    public string Url { get; private set; } = "";
    public MqttServer Server { get; private set; } = null!;
    public ConcurrentQueue<Connect> Connects { get; } = new();
    /// <summary>(client id, topic filter) of every SUBSCRIBE, in order.</summary>
    public ConcurrentQueue<(string ClientId, string Filter)> Subscriptions { get; } = new();
    /// <summary>(client id, topic) of every publish the broker was handed.</summary>
    public ConcurrentQueue<(string ClientId, string Topic)> Publishes { get; } = new();

    public static async Task<TestRelay> StartAsync()
    {
        var dir = Directory.CreateTempSubdirectory("push-relay-").FullName;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = dir });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddConnections();
        builder.Services.AddHostedMqttServer(o => o.WithoutDefaultEndpoint());
        builder.Services.AddMqttConnectionHandler();
        var app = builder.Build();
        app.UseWebSockets();
        app.MapMqtt("/msh");

        var relay = new TestRelay(app, dir);
        var state = new RelayStateStore(Path.Combine(dir, "leases.json"), NullLogger<RelayStateStore>.Instance);
        var store = new ConversationStore(Options.Create(new HistoryOptions()), state);
        var auth = new RelayAuthOptions { Device = new RelayDeviceAuthOptions { Username = "relay", Password = "messenger" } };
        app.UseMqttServer(server =>
        {
            relay.Server = server;
            RelayGuards.Attach(server, new PublishRateLimiter(Options.Create(new RateLimitOptions())), auth,
                new RelayAdminOptions(), state, -1, NullLogger.Instance);
            HistoryWiring.Attach(server, store, new RelayRequestHandler(store, NullLogger<RelayRequestHandler>.Instance), NullLogger.Instance);
            server.ValidatingConnectionAsync += e =>
            {
                relay.Connects.Enqueue(new Connect(e.ClientId, e.UserName, e.AuthenticationMethod, e.AuthenticationData, e.KeepAlivePeriod ?? 0));
                return Task.CompletedTask;
            };
            server.InterceptingSubscriptionAsync += e =>
            {
                relay.Subscriptions.Enqueue((e.ClientId, e.TopicFilter.Topic));
                return Task.CompletedTask;
            };
            server.InterceptingPublishAsync += e =>
            {
                relay.Publishes.Enqueue((e.ClientId, e.ApplicationMessage.Topic));
                return Task.CompletedTask;
            };
        });

        await app.StartAsync();
        relay.Url = app.Urls.First().Replace("http://", "ws://") + "/msh";
        return relay;
    }

    /// <summary>A radio: logged in with the device username, no auth method.</summary>
    public async Task<IMqttClient> ConnectRadioAsync(string clientId = "radio-1")
    {
        var client = new MqttClientFactory().CreateMqttClient();
        await client.ConnectAsync(new MqttClientOptionsBuilder().WithWebSocketServer(o => o.WithUri(Url)).WithClientId(clientId)
            .WithProtocolVersion(MqttProtocolVersion.V311).WithCredentials("relay", "messenger").Build());
        return client;
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await _app.StopAsync(timeout.Token); }
        catch (OperationCanceledException) { }
        await _app.DisposeAsync();
        try { Directory.Delete(_dir, true); }
        catch (IOException) { }
    }
}

internal static class Wait
{
    /// <summary>Polls until <paramref name="condition"/> holds; fails the test after ten seconds.</summary>
    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500; i++)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        Xunit.Assert.Fail("Timed out waiting for " + what);
    }
}
