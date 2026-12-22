using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MQTTnet;
using MQTTnet.Packets;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Shared setup for the MqttService tests: a real identity service on a mock store.</summary>
internal static class MqttServiceTestKit
{
    public static MeshIdentityService Identity(IStorageInterop? storage = null)
        => new(storage ?? new Mock<IStorageInterop>().Object, NullLogger<MeshIdentityService>.Instance);
}

public class MqttService_RelayTests
{
    private readonly Mock<IMqttClient> _client = new();
    private readonly MeshIdentityService _identity = MqttServiceTestKit.Identity();
    private MqttClientOptions? _options;
    private readonly List<MqttApplicationMessage> _published = new();

    private MqttService Create(IEnumerable<MqttUserProperty>? connackProps = null, bool connected = false)
    {
        _client.SetupGet(c => c.IsConnected).Returns(connected);
        _client.Setup(c => c.ConnectAsync(It.IsAny<MqttClientOptions>(), It.IsAny<CancellationToken>()))
            .Callback<MqttClientOptions, CancellationToken>((o, _) => _options = o)
            .ReturnsAsync(new MqttClientConnectResult { UserProperties = connackProps?.ToList() ?? [] });
        _client.Setup(c => c.PublishAsync(It.IsAny<MqttApplicationMessage>(), It.IsAny<CancellationToken>()))
            .Callback<MqttApplicationMessage, CancellationToken>((m, _) => _published.Add(m))
            .ReturnsAsync(new MqttClientPublishResult(0, MqttClientPublishReasonCode.Success, null, []));
        return new MqttService(() => _client.Object, "ws://x/msh", "US", NullLogger<MqttService>.Instance, _identity);
    }

    private static ReadOnlyMemory<byte> Utf8(string v) => Encoding.UTF8.GetBytes(v);

    private static MqttApplicationMessageReceivedEventArgs Incoming(string topic, byte[] payload, long? relayMs = null)
    {
        var b = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload);
        if (relayMs is { } r) b = b.WithUserProperty(RelayMessenger.Shared.Services.RelayProperties.Time, Utf8(r.ToString()));
        return new MqttApplicationMessageReceivedEventArgs("c", b.Build(), new MqttPublishPacket(), (_, _) => Task.CompletedTask);
    }

    [Fact]
    public async Task Connect_UsesMqtt5_TheIdentityCheck_AndNoCatchUpProperties()
    {
        var service = Create();
        await service.ConnectAsync();

        Assert.NotNull(_options);
        Assert.Equal(MQTTnet.Formatter.MqttProtocolVersion.V500, _options!.ProtocolVersion);
        Assert.Equal(RelayProtocol.AuthMethod, _options.AuthenticationMethod);
        var me = await _identity.GetAsync();
        Assert.Equal(RelayIdentityProof.CreateHello(me.PublicKey), _options.AuthenticationData);
        Assert.NotNull(_options.EnhancedAuthenticationHandler);
        Assert.False(string.IsNullOrEmpty(_options.ClientId));
        Assert.Empty(_options.UserProperties ?? []);
    }

    /// <summary>MQTTnet hands a refusal back as a result. Taken for a connection, the reason was lost and the subscriptions failed instead.</summary>
    [Fact]
    public async Task ARefusedConnect_SaysWhy_AndIsNoConnection()
    {
        var service = Create();
        _client.Setup(c => c.ConnectAsync(It.IsAny<MqttClientOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MqttClientConnectResult { ResultCode = MqttClientConnectResultCode.QuotaExceeded, ReasonString = "too many", UserProperties = [] });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConnectAsync());

        Assert.Contains("QuotaExceeded (too many)", ex.Message);
        Assert.False(service.IsConnected);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task ARefusedSubscription_IsNoConnection()
    {
        var service = Create();
        await service.SubscribeAsync("msh/US/2/e/#");
        _client.Setup(c => c.SubscribeAsync(It.IsAny<MqttClientSubscribeOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MqttClientSubscribeOptions o, CancellationToken _) => new MqttClientSubscribeResult(1,
                [new MqttClientSubscribeResultItem(o.TopicFilters[0], MqttClientSubscribeResultCode.NotAuthorized)], null, []));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConnectAsync());

        Assert.False(service.IsConnected);
        await service.DisposeAsync();
    }

    /// <summary>A key made while the connect was under way: connected as the old one, Direct messages would fail until the next disconnect.</summary>
    [Fact]
    public async Task AKeyChangedWhileConnecting_ConnectsAgainWithTheNewOne()
    {
        var service = Create();
        service.MinReconnectDelay = TimeSpan.FromMilliseconds(10);
        await _identity.GetAsync();
        var hellos = new List<byte[]>();
        _client.Setup(c => c.ConnectAsync(It.IsAny<MqttClientOptions>(), It.IsAny<CancellationToken>()))
            .Returns(async (MqttClientOptions o, CancellationToken _) =>
            {
                lock (hellos) hellos.Add(o.AuthenticationData);
                if (hellos.Count == 1) await _identity.RegenerateAsync();
                else _client.SetupGet(c => c.IsConnected).Returns(true);
                return new MqttClientConnectResult { UserProperties = [] };
            });

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConnectAsync());
        for (var i = 0; i < 300 && !service.IsConnected; i++) await Task.Delay(10);

        Assert.True(service.IsConnected);
        Assert.Equal(RelayIdentityProof.CreateHello(_identity.Current!.PublicKey), hellos[^1]);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task EveryConnect_GetsAFreshClientId_BoundToTheProof()
    {
        var service = Create();
        await service.ConnectAsync();
        var first = _options!.ClientId;
        _client.SetupGet(c => c.IsConnected).Returns(false);
        await service.ConnectAsync();
        Assert.NotEqual(first, _options.ClientId);
    }

    [Fact]
    public async Task MeshMessage_CarriesTheRelayTime_AndIsAlwaysLive()
    {
        var service = Create();
        var got = new List<(string Topic, DateTime? Time, bool Replayed)>();
        service.RawMessageReceived += d => got.Add((d.Topic, d.RelayTime, d.Replayed));

        await service.HandleIncomingAsync(Incoming("msh/US/2/e/LongFast/!1", [1], relayMs: 1_700_000_000_000));
        await service.HandleIncomingAsync(Incoming("msh/US/2/e/LongFast/!1", [2]));

        Assert.False(got[0].Replayed);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000).UtcDateTime, got[0].Time);
        Assert.False(got[1].Replayed); // stored history never comes through MQTT
        Assert.Null(got[1].Time);
    }

    [Fact]
    public async Task MeshPublish_StillRefusesTopicsOutsideMsh()
    {
        var service = Create(connected: true);
        await Assert.ThrowsAsync<ArgumentException>(() => service.PublishAsync("relay/req", [1], MeshPublish.NoHeaders));
    }

    [Fact]
    public async Task MeshPublish_RaisesSent_AfterSending()
    {
        var service = Create(connected: true);
        var sentBefore = -1;
        service.OnActivity += k => { Assert.Equal(LinkActivity.Sent, k); sentBefore = _published.Count; };

        await service.PublishAsync("msh/US/2/e/LongFast/!1", [1], MeshPublish.NoHeaders);

        Assert.Equal(1, sentBefore);
    }

    [Fact]
    public async Task MeshPublish_CarriesItsHeaders_AsUserProperties()
    {
        var service = Create(connected: true);
        var headers = new Dictionary<string, string> { [AppHeaders.Kind] = AppHeaders.KindText, [AppHeaders.To] = new string('b', 64) };

        await service.PublishAsync("msh/US/2/e/PKI/!1", [1], headers);

        var properties = Assert.Single(_published).UserProperties!;
        Assert.Equal(headers.OrderBy(h => h.Key).Select(h => (h.Key, h.Value)), properties.OrderBy(p => p.Name).Select(p => (p.Name, p.ReadValueAsString())));
    }

    [Fact]
    public async Task MeshPublish_WithoutHeaders_CarriesNoUserProperty()
    {
        var service = Create(connected: true);
        await service.PublishAsync("msh/US/2/e/LongFast/!1", [1], MeshPublish.NoHeaders);
        Assert.True(Assert.Single(_published).UserProperties is null or { Count: 0 });
    }

    [Theory]
    [InlineData("relay-src")]      // the relay's own properties are not ours to send
    [InlineData("anything")]
    public async Task MeshPublish_RefusesAHeaderThatIsNotAnAppHeader(string name)
    {
        var service = Create(connected: true);
        await Assert.ThrowsAsync<ArgumentException>(() => service.PublishAsync("msh/US/2/e/LongFast/!1", [1], new Dictionary<string, string> { [name] = "x" }));
        Assert.Empty(_published);
    }

    [Fact]
    public async Task MeshPublish_AsksTheRelayToConfirm()
    {
        var service = Create(connected: true);
        await service.PublishAsync("msh/US/2/e/LongFast/!1", [1], MeshPublish.NoHeaders);
        Assert.Equal(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce, Assert.Single(_published).QualityOfServiceLevel);
    }

    [Theory]
    [InlineData(MqttClientPublishReasonCode.NotAuthorized, typeof(ArgumentException))]              // never accepted: give up
    [InlineData(MqttClientPublishReasonCode.QuotaExceeded, typeof(InvalidOperationException))]     // try again
    [InlineData(MqttClientPublishReasonCode.NoMatchingSubscribers, null)]                          // accepted; nobody listens now
    public async Task MeshPublish_TheRelaysAnswerDecides(MqttClientPublishReasonCode answer, Type? thrown)
    {
        var service = Create(connected: true);
        var raised = 0;
        service.OnActivity += _ => raised++;
        _client.Setup(c => c.PublishAsync(It.IsAny<MqttApplicationMessage>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MqttClientPublishResult(1, answer, null, []));

        var ex = await Record.ExceptionAsync(() => service.PublishAsync("msh/US/2/e/LongFast/!1", [1], MeshPublish.NoHeaders));

        Assert.Equal(thrown, ex?.GetType());
        Assert.Equal(thrown is null ? 1 : 0, raised);
    }

    [Fact]
    public async Task AFailingActivityHandler_DoesNotFailTheSentPublish()
    {
        var service = Create(connected: true);
        service.OnActivity += _ => throw new InvalidOperationException("a broken subscriber");

        await service.PublishAsync("msh/US/2/e/LongFast/!1", [1], MeshPublish.NoHeaders); // must not throw: the packet went out

        Assert.Single(_published);
    }

    [Fact]
    public async Task WhatComesIn_IsReceived_ForTheConnectionLight()
    {
        var service = Create(connected: true);
        var seen = new List<LinkActivity>();
        service.OnActivity += seen.Add;

        await service.HandleIncomingAsync(Incoming("msh/US/2/e/SomeoneElses/!1", [2]));
        Assert.Equal([LinkActivity.Received], seen);
    }

    [Fact]
    public async Task AFailingActivityHandler_DoesNotLoseAReceivedPacket()
    {
        var service = Create(connected: true);
        var received = 0;
        service.OnActivity += _ => throw new InvalidOperationException("a broken subscriber");
        service.RawMessageReceived += _ => received++;

        await service.HandleIncomingAsync(Incoming("msh/US/2/e/LongFast/!1", [2]));

        Assert.Equal(1, received);
    }

    [Fact]
    public async Task IdentityChange_WhileConnected_Reconnects()
    {
        var service = Create(connected: true);
        await service.ConnectAsync(); // marks the service as wanting a connection (already connected: no connect call)
        var connects = new TaskCompletionSource();
        _client.Setup(c => c.DisconnectAsync(It.IsAny<MqttClientDisconnectOptions>(), It.IsAny<CancellationToken>()))
            .Callback(() => _client.SetupGet(c => c.IsConnected).Returns(false)).Returns(Task.CompletedTask);
        _client.Setup(c => c.ConnectAsync(It.IsAny<MqttClientOptions>(), It.IsAny<CancellationToken>()))
            .Callback<MqttClientOptions, CancellationToken>((o, _) => { _options = o; connects.TrySetResult(); })
            .ReturnsAsync(new MqttClientConnectResult());

        await _identity.RegenerateAsync();
        await connects.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var me = _identity.Current!;
        Assert.Equal(RelayIdentityProof.CreateHello(me.PublicKey), _options!.AuthenticationData);
    }

    [Fact]
    public async Task Rename_WhileConnected_KeepsTheConnection()
    {
        var service = Create();
        await service.ConnectAsync(); // proves the current key
        _client.SetupGet(c => c.IsConnected).Returns(true);

        await _identity.UpdateNamesAsync("New name", "NEW"); // the relay never sees names: nothing to prove again
        await Task.Delay(50);

        _client.Verify(c => c.DisconnectAsync(It.IsAny<MqttClientDisconnectOptions>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.ConnectAsync(It.IsAny<MqttClientOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
