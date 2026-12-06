using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using MQTTnet;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class MqttService_ConnectionStatusTests
{
    private readonly Mock<IMqttClient> _mockClient;
    private readonly Mock<ILogger<MqttService>> _mockLogger;
    private readonly Mock<IStorageInterop> _mockStorage;

    public MqttService_ConnectionStatusTests()
    {
        _mockClient = new Mock<IMqttClient>();
        _mockLogger = new Mock<ILogger<MqttService>>();
        _mockStorage = new Mock<IStorageInterop>();
    }

    [Fact]
    public void ExposesConnectionDetails()
    {
        var service = new MqttService(_mockClient.Object, "ws://localhost:5000/msh", "US", _mockLogger.Object, MqttServiceTestKit.Identity(_mockStorage.Object));

        Assert.False(service.IsConnected);
        Assert.False(service.IsConnecting);
        Assert.Equal("ws://localhost:5000/msh", service.BrokerUrl);
        Assert.Equal("US", service.Region);
        Assert.Null(service.LastConnectedAtUtc);
        Assert.Null(service.LastDisconnectedAtUtc);
    }

    [Fact]
    public async Task ConnectAsync_ClearsConnectingStateWhenComplete()
    {
        var service = new MqttService(_mockClient.Object, "ws://localhost:5000/msh", "US", _mockLogger.Object, MqttServiceTestKit.Identity(_mockStorage.Object));

        await service.ConnectAsync(CancellationToken.None);

        Assert.False(service.IsConnecting);
        Assert.False(service.IsConnected);
    }
}
