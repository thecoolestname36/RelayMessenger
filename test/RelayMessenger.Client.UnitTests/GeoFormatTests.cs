using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class GeoFormatTests
{
    [Fact]
    public void SamePlace_IsWithinTenMetres_WithoutABearing()
    {
        var (km, bearing) = GeoFormat.Between(44.0, -121.0, 44.0, -121.0);
        Assert.Equal("Within 10 m", GeoFormat.Distance(km, bearing));
    }

    [Fact]
    public void OneDegreeNorth_IsAbout111Km_North()
    {
        var (km, bearing) = GeoFormat.Between(44.0, -121.0, 45.0, -121.0);
        Assert.InRange(km, 110.5, 111.8);
        Assert.Equal("111 km N", GeoFormat.Distance(km, bearing));
    }

    [Theory]
    [InlineData(0.35, 45, "350 m NE")]
    [InlineData(4.24, 180, "4.2 km S")]
    [InlineData(37.4, 270, "37 km W")]
    [InlineData(2, 359, "2.0 km N")]
    public void Distance_PicksUnitsAndCompassPoint(double km, double bearing, string expected)
        => Assert.Equal(expected, GeoFormat.Distance(km, bearing));
}
