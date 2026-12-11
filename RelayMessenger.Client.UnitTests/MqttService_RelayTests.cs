using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MQTTnet;
using MQTTnet.Packets;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Shared;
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

    private static MqttApplicationMessageReceivedEventArgs Incoming(string topic, byte[] payload, bool replayed = false, long? relayMs = null)
    {
        var b = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload);
        if (relayMs is { } r) b = b.WithUserProperty(RelayProtocol.RelayTimeProperty, Utf8(r.ToString()));
        if (replayed) b = b.WithUserProperty(RelayProtocol.ReplayFlagProperty, Utf8("1"));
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

    [Theory]
    [InlineData("admin", "admin")]
    [InlineData("approved", "approved")]
    [InlineData("anonymous", "anonymous")]
    [InlineData("bogus", "anonymous")]
    public async Task Connack_RelayAccess_IsRead(string sent, string expected)
    {
        var service = Create();
        Assert.Equal(RelayAccess.Anonymous, service.RelayAccess);
        var result = new MqttClientConnectResult { UserProperties = [new(RelayProtocol.AccessProperty, Utf8(sent))] };
        await service.HandleConnectedAsync(new MqttClientConnectedEventArgs(result));
        Assert.Equal(expected, service.RelayAccess);
    }

    [Fact]
    public async Task Connack_WithoutAccess_IsAnonymous_AndDisconnectResetsIt()
    {
        var service = Create();
        await service.HandleConnectedAsync(new MqttClientConnectedEventArgs(
            new MqttClientConnectResult { UserProperties = [new(RelayProtocol.AccessProperty, Utf8("admin"))] }));
        Assert.Equal(RelayAccess.Admin, service.RelayAccess);
        await service.HandleDisconnectedAsync(new MqttClientDisconnectedEventArgs(true, null, MqttClientDisconnectReason.NormalDisconnection, null, null, null));
        Assert.Equal(RelayAccess.Anonymous, service.RelayAccess);
    }

    [Fact]
    public async Task RelayResponse_IsParsedAndRaised_NotForwardedAsMeshData()
    {
        var service = Create();
        var responses = new List<RelayResponse>();
        var raw = 0;
        service.RelayResponseReceived += responses.Add;
        service.RawMessageReceived += _ => raw++;

        var json = RelayJson.Serialize(new RelayResponse { Op = RelayOps.LeaseRemoveAll, Id = "h1", Count = 3 });
        await service.HandleIncomingAsync(Incoming(RelayProtocol.ResponseTopic, json));

        var r = Assert.Single(responses);
        Assert.Equal("h1", r.Id);
        Assert.Equal(3, r.Count);
        Assert.Equal(0, raw);
    }

    [Fact]
    public async Task MalformedRelayResponse_IsIgnored()
    {
        var service = Create();
        var responses = 0;
        service.RelayResponseReceived += _ => responses++;
        await service.HandleIncomingAsync(Incoming(RelayProtocol.ResponseTopic, Encoding.UTF8.GetBytes("{not json")));
        await service.HandleIncomingAsync(Incoming(RelayProtocol.ResponseTopic, Encoding.UTF8.GetBytes("{\"id\":\"x\"}"))); // no op
        Assert.Equal(0, responses);
    }

    [Fact]
    public async Task MeshMessage_CarriesTheReplayFlagAndRelayTime()
    {
        var service = Create();
        var got = new List<(string Topic, DateTime? Time, bool Replayed)>();
        service.RawMessageReceived += d => got.Add((d.Topic, d.RelayTime, d.Replayed));

        await service.HandleIncomingAsync(Incoming("msh/US/2/e/LongFast/!1", [1], replayed: true, relayMs: 1_700_000_000_000));
        await service.HandleIncomingAsync(Incoming("msh/US/2/e/LongFast/!1", [2]));

        Assert.True(got[0].Replayed);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000).UtcDateTime, got[0].Time);
        Assert.False(got[1].Replayed);
        Assert.Null(got[1].Time);
    }

    [Fact]
    public async Task SendRelayRequest_PublishesJsonToTheRequestTopic_Qos0_NotRetained()
    {
        var service = Create(connected: true);
        await service.SendRelayRequestAsync(new RelayRequest { Op = RelayOps.LeaseAdd, Id = "h9", Conversation = "ch:8:LongFast" });

        var m = Assert.Single(_published);
        Assert.Equal(RelayProtocol.RequestTopic, m.Topic);
        Assert.Equal(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtMostOnce, m.QualityOfServiceLevel);
        Assert.False(m.Retain);
        var back = RelayJson.Deserialize<RelayRequest>(System.Buffers.BuffersExtensions.ToArray(m.Payload));
        Assert.Equal("h9", back!.Id);
        Assert.Equal(RelayOps.LeaseAdd, back.Op);
    }

    [Fact]
    public async Task SendRelayRequest_WhenNotConnected_Throws()
    {
        var service = Create(connected: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SendRelayRequestAsync(new RelayRequest { Op = RelayOps.LeaseList }));
    }

    [Fact]
    public async Task MeshPublish_StillRefusesTopicsOutsideMsh()
    {
        var service = Create(connected: true);
        await Assert.ThrowsAsync<ArgumentException>(() => service.PublishAsync(RelayProtocol.RequestTopic, [1]));
    }

    [Fact]
    public async Task Requests_AndMeshPublishes_ShareOnePaceBelowTheRelaysLimit()
    {
        // Burst 3 from the relay: two publishes go at once (one token stays in reserve), the third waits for a refill.
        var service = Create(connected: true);
        await service.HandleConnectedAsync(new MqttClientConnectedEventArgs(new MqttClientConnectResult
        {
            UserProperties = [new(RelayProtocol.RateIntervalProperty, Utf8("300")), new(RelayProtocol.RateBurstProperty, Utf8("3"))],
        }));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await service.SendRelayRequestAsync(new RelayRequest { Op = RelayOps.LeaseList });
        await service.PublishAsync("msh/US/2/e/LongFast/!1", [1]);
        Assert.True(sw.ElapsedMilliseconds < 200, "within the burst");
        await service.SendRelayRequestAsync(new RelayRequest { Op = RelayOps.LeaseList });
        Assert.True(sw.ElapsedMilliseconds >= 250, "the third waited for the pace (" + sw.ElapsedMilliseconds + " ms)");
        Assert.Equal(3, _published.Count);
    }

    [Fact]
    public async Task MeshPublish_RaisesSent_AfterSending()
    {
        var service = Create(connected: true);
        var sentBefore = -1;
        service.OnActivity += k => { Assert.Equal(LinkActivity.Sent, k); sentBefore = _published.Count; };

        await service.PublishAsync("msh/US/2/e/LongFast/!1", [1]);

        Assert.Equal(1, sentBefore);
    }

    [Fact]
    public async Task MeshPublish_AsksTheRelayToConfirm()
    {
        var service = Create(connected: true);
        await service.PublishAsync("msh/US/2/e/LongFast/!1", [1]);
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

        var ex = await Record.ExceptionAsync(() => service.PublishAsync("msh/US/2/e/LongFast/!1", [1]));

        Assert.Equal(thrown, ex?.GetType());
        Assert.Equal(thrown is null ? 1 : 0, raised);
    }

    [Fact]
    public async Task AFailingActivityHandler_DoesNotFailTheSentPublish()
    {
        var service = Create(connected: true);
        service.OnActivity += _ => throw new InvalidOperationException("a broken subscriber");

        await service.PublishAsync("msh/US/2/e/LongFast/!1", [1]); // must not throw: the packet went out

        Assert.Single(_published);
    }

    [Fact]
    public async Task NoActivity_WhenThePublishThrows_OrForRelayRequests()
    {
        var service = Create(connected: true);
        var raised = 0;
        service.OnActivity += _ => raised++;
        _client.Setup(c => c.PublishAsync(It.IsAny<MqttApplicationMessage>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("link dropped"));

        await Assert.ThrowsAsync<PublishUnconfirmedException>(() => service.PublishAsync("msh/US/2/e/LongFast/!1", [1]));
        await Assert.ThrowsAsync<ArgumentException>(() => service.PublishAsync(RelayProtocol.RequestTopic, [1]));
        _client.SetupGet(c => c.IsConnected).Returns(false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PublishAsync("msh/US/2/e/LongFast/!1", [1]));
        Assert.Equal(0, raised);

        var ok = Create(connected: true); // a working client again
        var seen = new List<LinkActivity>();
        ok.OnActivity += seen.Add;
        await ok.SendRelayRequestAsync(new RelayRequest { Op = RelayOps.LeaseList });
        Assert.Empty(seen);
    }

    [Fact]
    public async Task WhatComesIn_IsReceivedOnlyWhenLive_AndRelayAnswersAreNot()
    {
        var service = Create(connected: true);
        var seen = new List<LinkActivity>();
        service.OnActivity += seen.Add;

        await service.HandleIncomingAsync(Incoming("msh/US/2/e/LongFast/!1", [1], replayed: true, relayMs: 1_700_000_000_000)); // history: not news
        Assert.Empty(seen);
        await service.HandleIncomingAsync(Incoming("msh/US/2/e/SomeoneElses/!1", [2]));
        Assert.Equal([LinkActivity.Received], seen);
        await service.HandleIncomingAsync(Incoming(RelayProtocol.ResponseTopic, Encoding.UTF8.GetBytes("{\"op\":\"lease.list\",\"ok\":true}")));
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
