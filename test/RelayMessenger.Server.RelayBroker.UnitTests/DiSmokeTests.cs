using Microsoft.AspNetCore.Mvc.Testing;

namespace RelayMessenger.Server.RelayBroker.UnitTests;

public class DiSmokeTests
{
    private readonly WebApplicationFactory<Program> _factory = new();

    [Fact]
    public async Task Relay_StartsCorrectly()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/");
        Assert.True(response.IsSuccessStatusCode);
    }
}
