using System.Net;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using Meshtastic.Crypto;
using RelayMessenger.Shared;

namespace RelayMessenger.RegressionTests;

/// <summary>
/// A raw web session on a LOCAL test relay: MQTT 5 over the relay's WebSocket with the identity proof, as the web client's
/// <c>MqttService</c> connects. It carries live mesh traffic only (<c>msh/</c>): there is no <c>relay/req</c> any more, and
/// history, leases and access are REST (<see cref="ServicesClient"/>). Like the fake radio it refuses a relay that is not on loopback.
/// </summary>
internal sealed class WebSession : IDisposable
{
    private readonly IMqttClient _client = new MqttClientFactory().CreateMqttClient();
    private long _packets;

    private WebSession() { }

    /// <summary>Mesh packets received on the subscription so far.</summary>
    public long Packets => Interlocked.Read(ref _packets);

    public static Uri Endpoint()
    {
        var uri = new Uri(Environment.GetEnvironmentVariable("RELAY_WS") ?? "ws://127.0.0.1:5000/msh");
        var loopback = uri.Host == "localhost" || (IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip));
        if (!loopback) throw new InvalidOperationException($"RELAY_WS host {uri.Host} is not a loopback address: this tool only talks to a local test relay.");
        return uri;
    }

    public static async Task<WebSession> ConnectAsync(byte[] privateKey)
    {
        var session = new WebSession();
        var publicKey = PKIEncryption.GetPublicKeyFromPrivateKey(privateKey);
        session._client.ApplicationMessageReceivedAsync += _ => { Interlocked.Increment(ref session._packets); return Task.CompletedTask; };
        var builder = new MqttClientOptionsBuilder()
            .WithWebSocketServer(o => o.WithUri(Endpoint().ToString()))
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithTimeout(TimeSpan.FromSeconds(15))
            .WithCleanSession(true);
        RelayAuthHandler.Apply(builder, privateKey, publicKey, "web-" + Guid.NewGuid().ToString("N")[..16]);
        await session._client.ConnectAsync(builder.Build());
        await session._client.SubscribeAsync(new MqttTopicFilterBuilder().WithTopic("msh/US/2/e/#").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce).Build());
        return session;
    }

    public void Dispose() => _client.Dispose();
}
