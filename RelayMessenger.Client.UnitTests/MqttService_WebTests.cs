using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MQTTnet;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The <c>web/</c> lane of the connection: filters, <c>web-dm</c>, publish, receive (docs/direct-delivery-plan.md, Client).</summary>
public class MqttService_WebTests : IAsyncDisposable
{
    private static readonly byte[] Other = Enumerable.Range(101, 32).Select(i => (byte)i).ToArray();

    private readonly MeshIdentityService _identity = MqttServiceTestKit.Identity();
    private readonly List<string?> _answers = new(); // the CONNACK's web-dm of each connect, in order; null = not said
    private readonly List<string> _subscribed = new();
    private readonly List<MqttApplicationMessage> _published = new();
    private int _connects;
    private bool _connected;
    private string? _lastDefault = "1";
    private readonly List<(string Name, string Value)> _extraProps = new();
    private readonly MqttService _service;

    public MqttService_WebTests()
    {
        _service = MqttServiceTestKit.Service(Create, _identity);
        _service.MinReconnectDelay = _service.MaxReconnectDelay = TimeSpan.FromMilliseconds(10);
    }

    public ValueTask DisposeAsync() => _service.DisposeAsync();

    private IMqttClient Create()
    {
        var client = new Mock<IMqttClient>();
        client.SetupGet(c => c.IsConnected).Returns(() => _connected);
        client.Setup(c => c.ConnectAsync(It.IsAny<MqttClientOptions>(), It.IsAny<CancellationToken>()))
            .Returns<MqttClientOptions, CancellationToken>((_, _) =>
            {
                var n = Interlocked.Increment(ref _connects) - 1;
                var answer = n < _answers.Count ? _answers[n] : _lastDefault;
                _connected = true;
                var props = new List<MqttUserProperty>();
                if (answer is not null) props.Add(Prop(RelayProtocol.WebDmProperty, answer));
                foreach (var (name, value) in _extraProps) props.Add(Prop(name, value));
                return Task.FromResult(new MqttClientConnectResult { UserProperties = props });
            });
        client.Setup(c => c.SubscribeAsync(It.IsAny<MqttClientSubscribeOptions>(), It.IsAny<CancellationToken>()))
            .Returns<MqttClientSubscribeOptions, CancellationToken>((o, _) =>
            {
                lock (_subscribed) _subscribed.AddRange(o.TopicFilters.Select(f => f.Topic));
                return Task.FromResult<MqttClientSubscribeResult>(null!);
            });
        client.Setup(c => c.DisconnectAsync(It.IsAny<MqttClientDisconnectOptions>(), It.IsAny<CancellationToken>()))
            .Callback(() => _connected = false).Returns(Task.CompletedTask);
        client.Setup(c => c.PublishAsync(It.IsAny<MqttApplicationMessage>(), It.IsAny<CancellationToken>()))
            .Callback<MqttApplicationMessage, CancellationToken>((m, _) => { lock (_published) _published.Add(m); })
            .ReturnsAsync(new MqttClientPublishResult(1, MqttClientPublishReasonCode.Success, null, []));
        client.Setup(c => c.Dispose()).Callback(() => _connected = false);
        return client.Object;
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException();
            await Task.Delay(5);
        }
    }

    private List<string> Subscribed() { lock (_subscribed) return _subscribed.ToList(); }
    private int PublishedCount() { lock (_published) return _published.Count; }

    private async Task<string> OwnTopic(string kind = WebTopic.Text)
    {
        var key = (await _identity.GetAsync()).PublicKey;
        return WebTopic.ForMessage(kind, Other, key).Topic;
    }

    private static MqttUserProperty Prop(string name, string value) => new(name, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(value));

    private static MqttApplicationMessageReceivedEventArgs Incoming(string topic, byte[] payload, params (string Name, string Value)[] props)
    {
        var b = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload);
        foreach (var (name, value) in props) b = b.WithUserProperty(name, Encoding.UTF8.GetBytes(value));
        return new MqttApplicationMessageReceivedEventArgs("c", b.Build(), new MqttPublishPacket(), (_, _) => Task.CompletedTask);
    }

    [Fact]
    public async Task AProvenConnection_IsReadyOnlyOnceBothFiltersOfItsKeyAreIn()
    {
        Assert.Equal(WebDmStatus.NotConnected, _service.WebDm);
        var key = (await _identity.GetAsync()).PublicKey;
        List<string>? atAnnounce = null;
        WebDmStatus? statusAtAnnounce = null;
        _service.OnConnectionStatusChanged += up =>
        {
            if (!up) return;
            atAnnounce = Subscribed();
            statusAtAnnounce = _service.WebDm;
        };

        await _service.ConnectAsync();

        Assert.Equal(WebDmStatus.Ready, _service.WebDm);
        Assert.Equal(WebDmStatus.Ready, statusAtAnnounce);
        Assert.Equal([WebTopic.ToMeFilter(key), WebTopic.FromMeFilter(key)], atAnnounce); // in before "connected" was said
    }

    [Fact]
    public async Task TheWebFilters_AreNotKeptWithTheOtherSubscriptions()
    {
        await _service.SubscribeAsync("msh/US/2/e/#");
        await _service.ConnectAsync();
        var key = (await _identity.GetAsync()).PublicKey;
        _subscribed.Clear();

        // A second connect applies what was asked for again, and makes the web/ filters again from the key it proves.
        _connected = false;
        await _service.HandleDisconnectedAsync(new MqttClientDisconnectedEventArgs(true, null, MqttClientDisconnectReason.NormalDisconnection, "", null, null));
        await Eventually(() => _service.IsConnected);

        Assert.Equal(1, Subscribed().Count(t => t == "msh/US/2/e/#"));
        Assert.Equal(1, Subscribed().Count(t => t == WebTopic.ToMeFilter(key)));
    }

    [Fact]
    public async Task AConnectionTheRelayDidNotSayAnythingAbout_IsUnproven_WithNoWebFilters()
    {
        _lastDefault = null;
        await _service.ConnectAsync();

        Assert.Equal(WebDmStatus.Unproven, _service.WebDm);
        Assert.DoesNotContain(Subscribed(), t => t.StartsWith("web/"));
        Assert.Equal(1, _connects); // nothing said: nothing to repeat
    }

    /// <summary>The relay answered, so it is not the network of a phone waking up: a key it cannot confirm waits as always.</summary>
    [Fact]
    public async Task AKeyTheRelayCannotConfirm_IsNotRepeatedQuickly_AfterAResume()
    {
        _service.MinReconnectDelay = _service.MaxReconnectDelay = TimeSpan.FromHours(1);
        _service.HurriedWaits = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)];
        _answers.AddRange(["1", "0"]);
        await _service.ConnectAsync();
        _connected = false;

        await _service.ResumeAsync();
        await Eventually(() => _connects == 2);
        await Task.Delay(200);

        Assert.Equal(2, _connects);
    }

    [Fact]
    public async Task ADirectSend_WithoutWebDm1_PublishesNothing()
    {
        _lastDefault = "0";
        _answers.AddRange(["0", "0", "0", "0"]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ConnectAsync());
        await Eventually(() => _service.IsConnected);
        var topic = await OwnTopic();

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.PublishWebAsync(topic, [1]));

        Assert.Equal(WebDmStatus.Unproven, _service.WebDm);
        Assert.Equal(0, PublishedCount());
    }

    [Fact]
    public async Task ADirectSend_WhileNotConnected_Throws_AndPublishesNothing()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await _service.PublishWebAsync(await OwnTopic(), [1]));
        Assert.Equal(0, PublishedCount());
    }

    [Fact]
    public async Task WebDm0_ConnectsAgain_ThreeTimesAtMost_ThenStaysConnectedForMsh()
    {
        _lastDefault = "0";
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ConnectAsync());

        await Eventually(() => _service.IsConnected);
        await Task.Delay(150); // no fourth try comes
        Assert.Equal(1 + MqttService.MaxUnprovenRetries, _connects);
        Assert.True(_service.IsConnected);
        Assert.Equal(WebDmStatus.Unproven, _service.WebDm);
        Assert.DoesNotContain(Subscribed(), t => t.StartsWith("web/"));
    }

    [Fact]
    public async Task AfterTheThreeTries_LaterConnectsTakeWhatTheyGet_WithoutThreeMore()
    {
        _lastDefault = "0";
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ConnectAsync());
        await Eventually(() => _service.IsConnected);
        var before = _connects;

        _connected = false;
        await _service.ConnectAsync(); // one connect, and the connection is kept although it is still unproven

        Assert.Equal(before + 1, _connects);
        Assert.True(_service.IsConnected);
        await Task.Delay(100);
        Assert.Equal(before + 1, _connects);
    }

    [Fact]
    public async Task AfterTheThreeTries_ALaterConnectThatIsProven_IsReady_AndTheTriesStartOverForALaterFailure()
    {
        _lastDefault = "0";
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ConnectAsync());
        await Eventually(() => _service.IsConnected);
        var key = (await _identity.GetAsync()).PublicKey;

        _lastDefault = "1";
        _connected = false;
        await _service.ConnectAsync();

        Assert.Equal(WebDmStatus.Ready, _service.WebDm);
        Assert.Contains(WebTopic.ToMeFilter(key), Subscribed());

        _lastDefault = "0";
        _connected = false;
        var before = _connects;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ConnectAsync()); // a fresh set of tries
        await Eventually(() => _service.IsConnected);
        Assert.Equal(before + 1 + MqttService.MaxUnprovenRetries, _connects);
    }

    [Fact]
    public async Task AChangeOfKey_StartsTheTriesOver_AndNeverSubscribesTheOldKeysFilter()
    {
        _lastDefault = "0";
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ConnectAsync());
        await Eventually(() => _service.IsConnected);
        var oldKey = (await _identity.GetAsync()).PublicKey;
        var before = _connects;

        _lastDefault = "1";
        await _identity.RegenerateAsync(); // the key changed: connect again, prove the new one
        await Eventually(() => _connects > before && _service.WebDm == WebDmStatus.Ready);

        var newKey = (await _identity.GetAsync()).PublicKey;
        Assert.NotEqual(oldKey, newKey);
        Assert.Contains(WebTopic.ToMeFilter(newKey), Subscribed());
        Assert.Contains(WebTopic.FromMeFilter(newKey), Subscribed());
        Assert.DoesNotContain(WebTopic.ToMeFilter(oldKey), Subscribed());
        Assert.DoesNotContain(WebTopic.FromMeFilter(oldKey), Subscribed());
    }

    [Fact]
    public async Task AKeyThatChanged_IsTriedThreeTimesAgain_EvenAfterTheOldOneUsedItsTries()
    {
        _lastDefault = "0";
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ConnectAsync());
        await Eventually(() => _service.IsConnected);
        var before = _connects;

        await _identity.RegenerateAsync();
        await Eventually(() => _connects >= before + 1 + MqttService.MaxUnprovenRetries);
        await Eventually(() => _service.IsConnected);
        await Task.Delay(100);

        Assert.Equal(before + 1 + MqttService.MaxUnprovenRetries, _connects);
    }

    [Fact]
    public async Task PublishWebAsync_TakesNoMshTopic_AndPublishAsyncNoWebTopic()
    {
        await _service.ConnectAsync();
        var webTopic = await OwnTopic();

        await Assert.ThrowsAsync<ArgumentException>(() => _service.PublishWebAsync("msh/US/2/e/LongFast/!1", [1]));
        await Assert.ThrowsAsync<ArgumentException>(() => _service.PublishAsync(webTopic, [1], MeshPublish.NoHeaders));
        await Assert.ThrowsAsync<ArgumentException>(() => _service.PublishWebAsync("web/1/dm/text/not-a-key/not-a-key", [1]));

        Assert.Equal(0, PublishedCount());
    }

    [Fact]
    public async Task PublishWebAsync_TakesOnlyATopicFromTheKeyThisConnectionProved()
    {
        await _service.ConnectAsync();
        var mine = (await _identity.GetAsync()).PublicKey;
        var someoneElsesSend = WebTopic.ForMessage(WebTopic.Text, mine, Other).Topic;

        await Assert.ThrowsAsync<ArgumentException>(() => _service.PublishWebAsync(someoneElsesSend, [1]));
        Assert.Equal(0, PublishedCount());

        var raised = new List<LinkActivity>();
        _service.OnActivity += raised.Add;
        await _service.PublishWebAsync(await OwnTopic(), [1, 2]);

        var sent = Assert.Single(_published);
        Assert.Equal(MqttQualityOfServiceLevel.AtLeastOnce, sent.QualityOfServiceLevel);
        Assert.False(sent.Retain);
        Assert.True(sent.UserProperties is null or { Count: 0 }); // nothing of web/ carries an app header: its topic names both keys and the kind
        Assert.Equal([LinkActivity.Sent], raised);
    }

    [Theory]
    [InlineData(MqttClientPublishReasonCode.NotAuthorized, typeof(ArgumentException))]
    [InlineData(MqttClientPublishReasonCode.QuotaExceeded, typeof(InvalidOperationException))]
    [InlineData(MqttClientPublishReasonCode.NoMatchingSubscribers, null)] // the relay says plain success, and so does this: sent
    public async Task PublishWeb_TheRelaysAnswerDecides_AsForMsh(MqttClientPublishReasonCode answer, Type? thrown)
    {
        var topic = await OwnTopic();
        await using var service = MqttServiceTestKit.Service(() =>
        {
            var up = false;
            var c = new Mock<IMqttClient>();
            c.SetupGet(x => x.IsConnected).Returns(() => up);
            c.Setup(x => x.ConnectAsync(It.IsAny<MqttClientOptions>(), It.IsAny<CancellationToken>()))
                .Callback(() => up = true)
                .ReturnsAsync(new MqttClientConnectResult { UserProperties = [Prop(RelayProtocol.WebDmProperty, "1")] });
            c.Setup(x => x.SubscribeAsync(It.IsAny<MqttClientSubscribeOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync((MqttClientSubscribeResult)null!);
            c.Setup(x => x.PublishAsync(It.IsAny<MqttApplicationMessage>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MqttClientPublishResult(1, answer, null, []));
            return c.Object;
        }, _identity);
        await service.ConnectAsync();
        var raised = 0;
        service.OnActivity += _ => raised++;

        var ex = await Record.ExceptionAsync(() => service.PublishWebAsync(topic, [1]));

        Assert.Equal(thrown, ex?.GetType());
        Assert.Equal(thrown is null ? 1 : 0, raised);
    }

    [Fact]
    public async Task AWebMessage_RaisesOnlyItsOwnEvent_AndLightsTheActivity()
    {
        await _service.ConnectAsync();
        var web = new List<WebDelivery>();
        var mesh = new List<MeshDelivery>();
        var activity = new List<LinkActivity>();
        _service.WebMessageReceived += web.Add;
        _service.RawMessageReceived += mesh.Add;
        _service.OnActivity += activity.Add;
        var topic = await OwnTopic();

        await _service.HandleIncomingAsync(Incoming(topic, [1, 2, 3], (RelayProperties.Time, "1700000000000")));

        var got = Assert.Single(web);
        Assert.Equal(topic, got.Topic);
        Assert.Equal([1, 2, 3], got.Payload);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000).UtcDateTime, got.RelayTime);
        Assert.Empty(mesh);
        Assert.Equal([LinkActivity.Received], activity);
    }

    [Fact]
    public async Task AMeshMessage_RaisesOnlyItsOwnEvent()
    {
        var web = new List<WebDelivery>();
        var mesh = new List<MeshDelivery>();
        _service.WebMessageReceived += web.Add;
        _service.RawMessageReceived += mesh.Add;

        await _service.HandleIncomingAsync(Incoming("msh/US/2/e/LongFast/!1", [9]));

        Assert.Single(mesh);
        Assert.Empty(web);
    }

    [Fact]
    public async Task AFailingWebHandler_DoesNotStopTheNextMessage()
    {
        var web = 0;
        _service.WebMessageReceived += _ => { web++; throw new InvalidOperationException("a broken subscriber"); };

        await _service.HandleIncomingAsync(Incoming(await OwnTopic(), [1]));
        await _service.HandleIncomingAsync(Incoming(await OwnTopic(), [2]));

        Assert.Equal(2, web);
    }

    [Fact]
    public async Task TheProvenKey_ArrivesInTheMeshDelivery()
    {
        var key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        MeshDelivery? got = null;
        _service.RawMessageReceived += d => got = d;

        await _service.HandleIncomingAsync(Incoming("msh/US/2/e/LongFast/!1", [9],
            (RelayProperties.Source, RelayProperties.SourceWebProven), (RelayProperties.Key, Convert.ToBase64String(key))));

        Assert.Equal(key, got!.ProvenKey);
    }

    [Theory]
    [InlineData("not base64!")]
    [InlineData("AAAA")] // base64, but 3 bytes
    [InlineData("AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHw==")] // 31 bytes
    public async Task ARelayKeyThatIsNot32BytesOfBase64_IsNull(string text)
    {
        MeshDelivery? got = null;
        _service.RawMessageReceived += d => got = d;

        await _service.HandleIncomingAsync(Incoming("msh/US/2/e/LongFast/!1", [9],
            (RelayProperties.Source, RelayProperties.SourceWebProven), (RelayProperties.Key, text)));

        Assert.Null(got!.ProvenKey);
    }

    /// <summary>A key says something only beside "web-proven": the relay checked it for exactly that.</summary>
    [Theory]
    [InlineData(RelayProperties.SourceWeb)]
    [InlineData(RelayProperties.SourceRadio)]
    [InlineData(null)]
    public async Task AKeyWithoutWebProven_ProvesNothing(string? source)
    {
        MeshDelivery? got = null;
        _service.RawMessageReceived += d => got = d;
        var props = new List<(string, string)> { (RelayProperties.Key, Convert.ToBase64String(new byte[32])) };
        if (source is not null) props.Add((RelayProperties.Source, source));

        await _service.HandleIncomingAsync(Incoming("msh/US/2/e/LongFast/!1", [9], props.ToArray()));

        Assert.Null(got!.ProvenKey);
    }

    [Fact]
    public async Task AMeshMessageWithoutRelayProperties_ProvesNoKey()
    {
        MeshDelivery? got = null;
        _service.RawMessageReceived += d => got = d;

        await _service.HandleIncomingAsync(Incoming("msh/US/2/e/LongFast/!1", [9]));

        Assert.Null(got!.ProvenKey);
    }

    [Fact]
    public async Task TheWebBudget_ComesFromTheConnack_AndNeverWaitsForTheMeshBudget()
    {
        _extraProps.Add((RelayProtocol.WebRateIntervalProperty, "1500"));
        _extraProps.Add((RelayProtocol.WebRateBurstProperty, "4"));
        await _service.ConnectAsync();
        Assert.Equal(TimeSpan.FromMilliseconds(1500), _service.MinWebPublishInterval);
        Assert.Equal(TimeSpan.Zero, _service.MinPublishInterval);

        // Spend the mesh budget (burst 3 keeps 2 tokens), so a third mesh publish has to wait for its turn.
        await _service.PublishTextAsync();
        await _service.PublishTextAsync();
        var thirdMesh = _service.PublishTextAsync();
        var topic = await OwnTopic();

        await _service.PublishWebAsync(topic, [1]).WaitAsync(TimeSpan.FromMilliseconds(500));
        await _service.PublishWebAsync(topic, [2]).WaitAsync(TimeSpan.FromMilliseconds(500));
        await _service.PublishWebAsync(topic, [3]).WaitAsync(TimeSpan.FromMilliseconds(500)); // its own burst, untouched

        Assert.False(thirdMesh.IsCompleted);
        await thirdMesh;
    }
}
