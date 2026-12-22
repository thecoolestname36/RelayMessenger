namespace RelayMessenger.Client.Services;

/// <summary>
/// What counts as a place: finite, within the globe, and not (0, 0), which a device without a fix sends. Every position and
/// waypoint is checked here before it is kept: the map refuses to draw anything else, and one bad one would stop it for all.
/// </summary>
public static class GeoPoint
{
    public static bool IsValid(double latitude, double longitude)
        => double.IsFinite(latitude) && double.IsFinite(longitude)
           && latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180
           && (latitude != 0 || longitude != 0);
}
