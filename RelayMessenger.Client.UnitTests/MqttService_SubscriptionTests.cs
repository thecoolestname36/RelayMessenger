using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Xunit;
using MQTTnet;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using Microsoft.Extensions.Logging;
using RelayMessenger.Client.Services;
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
    public async Task SubscribeAsync_SubscribesAndKeepsNothingInStorage()
    {
        // Arrange
        var service = new MqttService(_mockClient.Object, "ws://localhost", "test-region", _mockLogger.Object, MqttServiceTestKit.Identity(_mockStorage.Object));
        var topic = "msh/test-subscription";

        // Act
        await service.SubscribeAsync(topic);

        // Assert: Verify client was notified of the new subscription
        _mockClient.Verify(c => c.SubscribeAsync(It.Is<MqttClientSubscribeOptions>(o => 
            o.TopicFilters.Exists(f => f.Topic == topic))), Times.Once);


        // Kept in memory only: a stored list outlived the region it was made for (and decided what was replayed).
        _mockStorage.Verify(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Connect_ResubscribesEverythingAskedFor()
    {
        // Arrange
        var service = new MqttService(_mockClient.Object, "ws://localhost", "test-region", _mockLogger.Object, MqttServiceTestKit.Identity(_mockStorage.Object));
        
        // Add topics to state via SubscribeAsync (which also hits the client)
        await service.SubscribeAsync("msh/topic1");
        await service.SubscribeAsync("msh/topic2");

        // Act: connecting subscribes everything this service was asked for (also what a reconnect does).

        await service.ConnectAsync(CancellationToken.None);

        // Assert: Verify that during ConnectAsync (which handles initial sync), it tried to subscribe to both
        _mockClient.Verify(c => c.SubscribeAsync(It.Is<MqttClientSubscribeOptions>(o => 
            o.TopicFilters.Exists(f => f.Topic == "msh/topic1"))), Times.AtLeastOnce);
        _mockClient.Verify(c => c.SubscribeAsync(It.Is<MqttClientSubscribeOptions>(o => 
            o.TopicFilters.Exists(f => f.Topic == "msh/topic2"))), Times.AtLeastOnce);
    }
}
