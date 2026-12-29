using Moq;
using Xunit;
using MQTTnet;
using Microsoft.Extensions.Logging;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Interops;

namespace RelayMessenger.Client.UnitTests;

public class MqttService_SubscriptionTests
{
    private readonly Mock<IMqttClient> _mockClient;
    private readonly Mock<ILogger<MqttService>> _mockLogger;
    private readonly Mock<IStorageInterop> _mockStorage;

    public MqttService_SubscriptionTests()
    {
        _mockClient = new Mock<IMqttClient>();
        _mockLogger = new Mock<ILogger<MqttService>>();
        _mockStorage = new Mock<IStorageInterop>();
    }

    [Fact]
    public async Task SubscribeAsync_WhileConnected_SubscribesAndKeepsNothingInStorage()
    {
        // Arrange
        _mockClient.SetupGet(c => c.IsConnected).Returns(true);
        var service = MqttServiceTestKit.Service(() => _mockClient.Object, MqttServiceTestKit.Identity(_mockStorage.Object), region: "test-region", logger: _mockLogger.Object);
        _mockStorage.Invocations.Clear(); // the identity was saved
        var topic = "msh/test-subscription";

        // Act
        await service.SubscribeAsync(topic);

        // Assert: Verify client was notified of the new subscription
        _mockClient.Verify(c => c.SubscribeAsync(It.Is<MqttClientSubscribeOptions>(o => 
            o.TopicFilters.Exists(f => f.Topic == topic)), It.IsAny<CancellationToken>()), Times.Once);

        // Kept in memory only: a stored list outlived the region it was made for (and decided what was replayed).
        _mockStorage.Verify(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Connect_SubscribesEverythingAskedForBeforeIt()
    {
        // Arrange: not connected yet, so asking only records the topics (the router subscribes before connecting).
        var connected = false;
        _mockClient.SetupGet(c => c.IsConnected).Returns(() => connected);
        _mockClient.Setup(c => c.ConnectAsync(It.IsAny<MqttClientOptions>(), It.IsAny<CancellationToken>()))
            .Callback(() => connected = true)
            .ReturnsAsync(new MqttClientConnectResult());
        _mockClient.Setup(c => c.SubscribeAsync(It.IsAny<MqttClientSubscribeOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MqttClientSubscribeResult(0, [], "", []));
        var service = MqttServiceTestKit.Service(() => _mockClient.Object, MqttServiceTestKit.Identity(_mockStorage.Object), region: "test-region", logger: _mockLogger.Object);

        await service.SubscribeAsync("msh/topic1");
        await service.SubscribeAsync("msh/topic2");
        _mockClient.Verify(c => c.SubscribeAsync(It.IsAny<MqttClientSubscribeOptions>(), It.IsAny<CancellationToken>()), Times.Never);

        // Act: connecting subscribes everything this service was asked for (also what a reconnect does).

        await service.ConnectAsync(CancellationToken.None);

        // Assert: Verify that during ConnectAsync (which handles initial sync), it tried to subscribe to both
        _mockClient.Verify(c => c.SubscribeAsync(It.Is<MqttClientSubscribeOptions>(o => 
            o.TopicFilters.Exists(f => f.Topic == "msh/topic1")), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        _mockClient.Verify(c => c.SubscribeAsync(It.Is<MqttClientSubscribeOptions>(o => 
            o.TopicFilters.Exists(f => f.Topic == "msh/topic2")), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }
}
