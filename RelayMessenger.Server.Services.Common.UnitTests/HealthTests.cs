using System.Net;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.UnitTests;

public class HealthTests
{
    [Fact]
    public async Task Live_AlwaysAnswers_AndReadyIsReadyWithNoRelayConnections()
    {
        await using var app = await TestApp.StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync(ServicesRoutes.HealthLive)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync(ServicesRoutes.HealthReady)).StatusCode);
    }

    [Fact]
    public async Task Ready_Is503WhileARelayConnectionIsDown()
    {
        await using var app = await TestApp.StartAsync();
        var registry = (RelayConnectionRegistry)app.Services.GetService(typeof(RelayConnectionRegistry))!;
        using var down = new RelayConnection("history", new Uri("ws://127.0.0.1:1/msh"), new RelayAccountOptions(), new RecordingHandler("a"),
            null, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, registry);
        var response = await app.Client.GetAsync(ServicesRoutes.HealthReady);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("history", await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync(ServicesRoutes.HealthLive)).StatusCode);
    }
}
