namespace RelayMessenger.Shared.UnitTests;

public sealed class StateSynchronizationTests
{
    [Fact]
    public void NodeStateModel_RetainsAssignedValues()
    {
        var model = new NodeStateModel
        {
            Id = 55u,
            Name = "MobileNode",
            Latitude = 10.0,
            Longitude = 20.0,
            LastSeen = DateTime.UtcNow
        };

        Assert.Equal(55u, model.Id);
        Assert.Equal(10.0, model.Latitude);
        Assert.Equal(20.0, model.Longitude);
    }
}
