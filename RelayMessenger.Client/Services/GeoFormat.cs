namespace RelayMessenger.Client.Services;

/// <summary>Great-circle distance and bearing between two points, and their display text (Nodes view).</summary>
public static class GeoFormat
{
    private const double EarthRadiusKm = 6371.0;
    private static readonly string[] Compass = ["N", "NE", "E", "SE", "S", "SW", "W", "NW"];

    /// <summary>Distance in km and initial bearing in degrees (0 = north) from point 1 to point 2.</summary>
    public static (double Km, double Bearing) Between(double lat1, double lon1, double lat2, double lon2)
    {
        static double Rad(double d) => d * Math.PI / 180.0;
        var p1 = Rad(lat1); var p2 = Rad(lat2);
        var dLat = p2 - p1; var dLon = Rad(lon2 - lon1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(p1) * Math.Cos(p2) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        var km = 2 * EarthRadiusKm * Math.Asin(Math.Min(1, Math.Sqrt(a)));
        var y = Math.Sin(dLon) * Math.Cos(p2);
        var x = Math.Cos(p1) * Math.Sin(p2) - Math.Sin(p1) * Math.Cos(p2) * Math.Cos(dLon);
        var bearing = (Math.Atan2(y, x) * 180.0 / Math.PI + 360.0) % 360.0;
        return (km, bearing);
    }

    /// <summary>"350 m NE", "4.2 km S", "37 km W"; under 10 m the bearing means nothing, so it is "Within 10 m".</summary>
    public static string Distance(double km, double bearing)
    {
        if (km < 0.01) return "Within 10 m";
        var d = km < 1 ? $"{km * 1000:F0} m" : km < 10 ? $"{km:F1} km" : $"{km:F0} km";
        return $"{d} {CompassPoint(bearing)}";
    }

    public static string CompassPoint(double bearing) => Compass[(int)Math.Round(((bearing % 360) + 360) % 360 / 45.0) % 8];
}
