using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Meshtastic.Crypto;
using Meshtastic.Protobufs;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.RegressionTests;

/// <summary>
/// A raw web session on a LOCAL test relay: MQTT 5 over the relay's WebSocket with the identity proof, as the web client's
/// <c>MqttService</c> connects. It hears live mesh traffic (<c>msh/</c>) and, once it holds one (<see cref="HoldAsync"/>), a Direct
/// channel (<c>web/1/ch/</c>); history, approvals and access are REST (<see cref="ServicesClient"/>). Like the fake radio it refuses a
/// relay that is not on loopback.
/// </summary>
internal sealed class WebSession : IDisposable
{
    private readonly IMqttClient _client = new MqttClientFactory().CreateMqttClient();
    private readonly byte[] _publicKey;
    private readonly List<string> _messages = [];
    private DirectChannelKey? _channel;
    private long _packets;

    private WebSession(byte[] publicKey) => _publicKey = publicKey;

    /// <summary>Mesh packets received on the subscription so far.</summary>
    public long Packets => Interlocked.Read(ref _packets);

    /// <summary>One line for each message received in the held channel.</summary>
    public string[] Messages
    {
        get { lock (_messages) return [.. _messages]; }
    }

    public static Uri Endpoint()
    {
        var uri = new Uri(Environment.GetEnvironmentVariable("RELAY_WS") ?? "ws://127.0.0.1:5000/msh");
        var loopback = uri.Host == "localhost" || (IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip));
        if (!loopback) throw new InvalidOperationException($"RELAY_WS host {uri.Host} is not a loopback address: this tool only talks to a local test relay.");
        return uri;
    }

    public static async Task<WebSession> ConnectAsync(byte[] privateKey)
    {
        var publicKey = PKIEncryption.GetPublicKeyFromPrivateKey(privateKey);
        var session = new WebSession(publicKey);
        session._client.ApplicationMessageReceivedAsync += e => { session.Receive(e.ApplicationMessage); return Task.CompletedTask; };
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

    /// <summary>Subscribes to a Direct channel with this session's <c>member-proof</c>; null when the relay granted it, else why not.</summary>
    public async Task<string?> HoldAsync(string name, byte[] expandedPsk)
    {
        var keys = DirectChannelKeys.Derive(name, expandedPsk);
        _channel = keys;
        var proof = DirectChannel.MemberProof(keys.ChannelId, DirectChannelKeys.SignMember(keys, _publicKey));
        var options = new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(f => f.WithTopic(WebTopic.ChannelFilter(keys.ChannelId)).WithAtLeastOnceQoS())
            .WithUserProperty(RelayProtocol.MemberProofProperty, new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(proof)))
            .Build();
        try
        {
            var result = await _client.SubscribeAsync(options);
            return result.Items.FirstOrDefault(i => i.ResultCode > MqttClientSubscribeResultCode.GrantedQoS2)?.ResultCode.ToString();
        }
        catch (Exception ex) { return ex.Message; } // the relay closes a session it refuses
    }

    /// <summary>Publishes a text in the held channel; <c>Refused</c> is null when the relay took it.</summary>
    public Task<(uint Id, string? Refused)> SayAsync(string text) => PublishAsync(WebTopic.Text, new WebText(text, NowMs, "Web tool", "WEB"));

    /// <summary>Says in the held channel that a link was made, which a history link's stamp is given for.</summary>
    public Task<(uint Id, string? Refused)> ShareAsync() => PublishAsync(WebTopic.Share, new WebShare(NowMs, "Web tool", "WEB"));

    private static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private async Task<(uint Id, string? Refused)> PublishAsync<T>(string kind, T content)
    {
        var keys = _channel ?? throw new InvalidOperationException("No channel is held.");
        var id = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        var topic = WebTopic.ForChannel(kind, keys.ChannelId, _publicKey);
        try
        {
            var result = await _client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(topic.Topic)
                .WithPayload(WebMessage.SealForChannel(keys.SealingKey, topic, id, ServicesJson.Serialize(content)))
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
            return (id, result.IsSuccess ? null : result.ReasonCode.ToString());
        }
        catch (Exception ex) { return (id, ex.Message); }
    }

    private void Receive(MqttApplicationMessage message)
    {
        if (!WebTopic.TryParse(message.Topic, out var topic))
        {
            Interlocked.Increment(ref _packets);
            return;
        }
        var payload = message.Payload.ToArray();
        var content = _channel is { } keys && WebMessage.TryReadId(payload, out _) ? WebMessage.OpenForChannel(keys.SealingKey, topic, payload) : null;
        WebMessage.TryReadId(payload, out var id);
        var line = $"got {topic.Kind} from {topic.From} id {id} {(content is null ? "unreadable" : Describe(topic.Kind, content))}";
        lock (_messages) _messages.Add(line);
    }

    private static string Describe(string kind, byte[] content)
    {
        switch (kind)
        {
            case WebTopic.Text when WebMessage.ReadText(content) is { } text:
                return $"name {text.Name} text {text.Text}";
            case WebTopic.React when WebMessage.ReadReaction(content) is { } reaction:
                return $"name {reaction.Name} emoji {reaction.Emoji} reply {reaction.ReplyId}";
            case WebTopic.Position when WebMessage.ReadLocation(content) is { } location:
                return FormattableString.Invariant($"name {location.Name} lat {location.Position.LatitudeI / 1e7:F5} lon {location.Position.LongitudeI / 1e7:F5} bits {location.Position.PrecisionBits}");
            case WebTopic.Pin when WebMessage.ReadPin(content) is { } pin:
                return $"name {pin.Name} pin {pin.PinId} title {pin.Title}";
            case WebTopic.Share when WebMessage.ReadShare(content) is { } share:
                return $"name {share.Name}";
            case WebTopic.NodeInfo:
                try { return $"name {User.Parser.ParseFrom(content).LongName}"; }
                catch (InvalidProtocolBufferException) { return "unreadable"; }
            default:
                return "unreadable";
        }
    }

    public void Dispose() => _client.Dispose();
}
