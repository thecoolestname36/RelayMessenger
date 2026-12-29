using System.Globalization;
using Microsoft.JSInterop;
using RelayMessenger.Client.Interops;

namespace RelayMessenger.Client.Services;

/// <summary>
/// Where the operator wants the map to look first (<c>Map:DefaultLatitude</c>, <c>DefaultLongitude</c>, <c>DefaultZoom</c>).
/// Latitude and longitude must both be given and in range; zoom is optional.
/// </summary>
public sealed record MapDefaultView(double Latitude, double Longitude, double Zoom)
{
    public const double DefaultZoom = 10;
    public const double MaxZoom = 22;

    /// <summary>
    /// Reads the three settings. Nothing set gives null and no problem. Anything missing, out of range or unreadable gives null
    /// and a <paramref name="problem"/> to log: the map then behaves as it does without a default view. Values come as text
    /// because a configuration value that is not a number would otherwise make the whole options object fail to build.
    /// </summary>
    public static MapDefaultView? FromSettings(string? latitude, string? longitude, string? zoom, out string? problem)
    {
        problem = null;
        var lat = Blank(latitude);
        var lon = Blank(longitude);
        var z = Blank(zoom);
        if (lat is null && lon is null && z is null) return null;
        if (lat is null || lon is null)
        {
            problem = "Map:DefaultLatitude and Map:DefaultLongitude must both be set.";
            return null;
        }
        if (!TryNumber(lat, out var la) || la is < -90 or > 90)
        {
            problem = $"Map:DefaultLatitude '{lat}' is not a latitude between -90 and 90.";
            return null;
        }
        if (!TryNumber(lon, out var lo) || lo is < -180 or > 180)
        {
            problem = $"Map:DefaultLongitude '{lon}' is not a longitude between -180 and 180.";
            return null;
        }
        var zoomValue = DefaultZoom;
        if (z is not null && (!TryNumber(z, out zoomValue) || zoomValue is < 0 or > MaxZoom))
        {
            problem = $"Map:DefaultZoom '{z}' is not a zoom between 0 and {MaxZoom}.";
            return null;
        }
        return new MapDefaultView(la, lo, zoomValue);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static bool TryNumber(string s, out double value)
        => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
}

/// <summary>
/// The "default view applies until the user moves the map" rule. Whether the map was ever moved is remembered in this browser
/// (localStorage <see cref="StorageKey"/>); until then every app load starts at the operator's default view and the map does
/// not fit itself to the nodes. Dragging, zooming or tapping "Me" counts as moving. "Reinstall the app" clears it.
/// </summary>
public sealed class MapStartView(IStorageInterop storage)
{
    public const string StorageKey = "map_moved";
    private bool? _moved;

    /// <summary>The view to start at: <paramref name="configured"/> while the map was never moved here, else null (today's behaviour).</summary>
    public async Task<MapDefaultView?> ResolveAsync(MapDefaultView? configured)
    {
        if (configured is null) return null;
        return await HasMovedAsync().ConfigureAwait(false) ? null : configured;
    }

    /// <summary>The user moved the map: the default view stops applying, on this load and every later one.</summary>
    public async Task MarkMovedAsync()
    {
        if (_moved == true) return;
        _moved = true;
        try { await storage.SetItemAsync(StorageKey, "1").ConfigureAwait(false); }
        catch (Exception ex) when (ex is JSException or InvalidOperationException) { /* kept for this visit only */ }
    }

    private async Task<bool> HasMovedAsync()
    {
        if (_moved is { } known) return known;
        try { _moved = await storage.GetItemAsync(StorageKey).ConfigureAwait(false) == "1"; }
        catch (Exception ex) when (ex is JSException or InvalidOperationException) { return false; }
        return _moved.Value;
    }
}
