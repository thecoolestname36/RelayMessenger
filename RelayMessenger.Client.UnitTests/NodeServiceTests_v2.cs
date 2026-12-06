using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Xunit;
using RelayMessenger.Client.Services;
using RelayMessenger.Shared;
using Microsoft.Extensions.Logging;

namespace RelayMessenger.Client.UnitTests;

public class NodeServiceTests_v2
{
    private readonly Mock<ILogger<NodeService>> _mockLogger;
    
    public NodeServiceTests_v2()
    {
        _mockLogger = new Mock<ILogger<NodeService>>();
    }


    [Fact]
    public void OnNodeUpdated_UpdatesLocalStateAndTriggersEvent()
    {
        // Arrange
        var service = new NodeService(_mockLogger.Object);
        bool eventFired = false;
        service.OnNodesUpdated += () => eventFired = true;

        var updatedNode = new NodeStateModel 
        { 
            Id = 100, 
            Name = "Test node", 
            Latitude = 1.0d, 
            Longitude = 2.0d,
            AltitudeMeters = 0.0,
            Snr = 0,
            Rssi = 0,
            LastSeen = DateTime.UtcNow,
            Region = "US",
            GatewayId = "test-gw"
        };

        // Act - Simulate MQTT event trigger by calling the internal method directly
        service.UpdateLocalNodeList(updatedNode);

        // Assert
        Assert.True(eventFired);
        var nodes = service.GetNodes();
        Assert.Single(nodes);
        Xunit.Assert.Equal((uint)100, nodes[0].Id);

    }

    [Fact]
    public void UpdateUser_RenamesExistingNodeAndExposesKey()
    {
        var service = new NodeService(_mockLogger.Object);
        service.UpdateLocalNodeList(new NodeStateModel { Id = 7, Name = "Unknown", Latitude = 1, Longitude = 2, Timestamp = DateTime.UtcNow });
        var key = new byte[32];
        service.UpdateUser(new MeshUser(7, "Seven", "SVN", key, "TBEAM", DateTime.UtcNow));

        Assert.Equal("Seven", service.GetNodes()[0].Name);
        Assert.Equal(key, service.GetPublicKey(7));
        Assert.Equal("Seven", service.DisplayName(7));
        Assert.Equal("!00000008", service.DisplayName(8));
        Assert.Single(service.GetUsers());
    }

    [Fact]
    public void UpdateLocalNodeList_FillsNameFromDirectory()
    {
        var service = new NodeService(_mockLogger.Object);
        service.UpdateUser(new MeshUser(9, "Nine", "NIN", null, "X", DateTime.UtcNow));
        service.UpdateLocalNodeList(new NodeStateModel { Id = 9, Name = "Unknown", Latitude = 1, Longitude = 2, Timestamp = DateTime.UtcNow });
        Assert.Equal("Nine", service.GetNodes()[0].Name);
    }

    [Fact]
    public void Telemetry_AndHops_NewestReportWins_EvenWhenHistoryArrivesLate()
    {
        var svc = new NodeService(Microsoft.Extensions.Logging.Abstractions.NullLogger<NodeService>.Instance);
        var now = DateTime.UtcNow;
        var raised = 0;
        svc.OnNodesUpdated += () => raised++;

        svc.UpdateTelemetry(new NodeTelemetry(7, 80, 4.0f, null, null, now));
        svc.UpdateTelemetry(new NodeTelemetry(7, 20, 3.5f, null, null, now.AddHours(-1))); // older: ignored
        svc.UpdateHops(new NodeHops(7, 1, now));
        svc.UpdateHops(new NodeHops(7, 4, now.AddHours(-1)));

        Assert.Equal(80u, svc.GetTelemetry(7)!.BatteryLevel);
        Assert.Equal(1, svc.GetHops(7)!.Hops);
        Assert.Equal(1, raised); // only the applied telemetry notifies; hops never do
        Assert.Null(svc.GetTelemetry(8));
    }
}
