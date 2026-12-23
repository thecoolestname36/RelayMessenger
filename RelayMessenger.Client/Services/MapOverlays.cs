using System.Text.Json;
using Microsoft.JSInterop;
using RelayMessenger.Client.Interops;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

public enum HeatmapMode { Density, Snr }

/// <summary>Which node-data overlays the map draws. Waypoints and precision circles default on; the busier ones default off.</summary>
public sealed record MapOverlaySettings(
    bool PrecisionCircles = true,
    bool NeighborLinks = false,
    bool Waypoints = true,
    bool Heatmap = false,
    HeatmapMode HeatmapMode = HeatmapMode.Density);

/// <summary>A node's shared-position privacy area: it reports its position rounded to a cell this big.</summary>
public sealed record PrecisionCircle(uint NodeId, double Latitude, double Longitude, double RadiusMeters);

/// <summary>A reported radio link between two positioned nodes.</summary>
public sealed record NeighborLine(uint FromId, uint ToId, string FromName, string ToName,
    double FromLatitude, double FromLongitude, double ToLatitude, double ToLongitude, double Snr);

/// <param name="Editable">We may change or delete it (unlocked, or locked to us).</param>
/// <param name="By">Who made (or last changed) it.</param>
/// <param name="Places">Where it was sent to and received from, the names; null when that is not known.</param>
/// <param name="Details">We sent it somewhere: its details say what became of that.</param>
public sealed record WaypointMarker(uint Id, string Name, string Description, string Icon, double Latitude, double Longitude, long? ExpiresMs,
    bool Editable = false, bool Locked = false, string By = "", string? Places = null, bool Details = false);

public sealed record HeatPoint(double Latitude, double Longitude, double Weight);

/// <summary>Everything JS needs to draw the overlays. A null/empty section means "draw nothing for it".</summary>
public sealed record MapOverlayPayload(
    IReadOnlyList<PrecisionCircle> Precision,
    IReadOnlyList<NeighborLine> Links,
    IReadOnlyList<WaypointMarker> Waypoints,
    IReadOnlyList<HeatPoint> Heat);

/// <summary>Builds the overlay payload from node data (pass already-filtered nodes; waypoints are filtered by <c>channels</c>, see <see cref="Shows"/>). Pure, so it is unit-tested without a browser.</summary>
public static class MapOverlayBuilder
{
    /// <summary>Links, circles and heat points for nodes/links not heard within this window are dropped.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    /// <summary>
    /// Half the size of the grid cell a position is rounded to when only <paramref name="precisionBits"/> of its 32 bits
    /// are shared (same formula as the Meshtastic web client). Null when the position is not reduced (0 or ≥ 32 bits).
    /// </summary>
    public static double? PrecisionRadiusMeters(int precisionBits)
    {
        if (precisionBits is <= 0 or >= 32) return null;
        var stepDegrees = Math.Pow(2, 32 - precisionBits) / 1e7;
        return Math.Round(0.5 * stepDegrees * 111_319.490793);
    }

    public static MapOverlayPayload Build(
        MapOverlaySettings settings,
        IReadOnlyCollection<NodeStateModel> nodes,
        IReadOnlyCollection<NodeLink> links,
        IReadOnlyCollection<MeshWaypoint> waypoints,
        Func<uint, string> nameOf,
        DateTime nowUtc,
        uint? myNodeNum = null,
        IReadOnlyCollection<string>? channels = null,
        Func<uint, PinEntry?>? pinOf = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var positioned = nodes.Where(n => !(n.Latitude == 0 && n.Longitude == 0)).ToDictionary(n => n.Id);
        bool Fresh(DateTime t) => t == default || nowUtc - t <= MaxAge;

        var precision = new List<PrecisionCircle>();
        if (settings.PrecisionCircles)
        {
            // Largest first, one circle per distinct place and size (several gateways repeat the same position).
            precision = positioned.Values.Where(n => Fresh(n.LastSeen))
                .Select(n => (Node: n, Radius: PrecisionRadiusMeters(n.PrecisionBits)))
                .Where(x => x.Radius is not null)
                .GroupBy(x => (x.Node.Latitude, x.Node.Longitude, x.Radius))
                .Select(g => g.First())
                .OrderByDescending(x => x.Radius)
                .Select(x => new PrecisionCircle(x.Node.Id, x.Node.Latitude, x.Node.Longitude, x.Radius!.Value))
                .ToList();
        }

        var lines = new List<NeighborLine>();
        if (settings.NeighborLinks)
        {
            lines = links.Where(l => Fresh(l.ReceivedUtc) && positioned.ContainsKey(l.From) && positioned.ContainsKey(l.To))
                .Select(l =>
                {
                    var a = positioned[l.From];
                    var b = positioned[l.To];
                    return new NeighborLine(l.From, l.To, nameOf(l.From), nameOf(l.To), a.Latitude, a.Longitude, b.Latitude, b.Longitude, l.Snr);
                })
                .ToList();
        }

        var markers = new List<WaypointMarker>();
        if (settings.Waypoints)
        {
            markers = waypoints.Where(w => w.ExpiresUtc is null || w.ExpiresUtc > nowUtc)
                .Select(w => (Waypoint: w, Pin: pinOf?.Invoke(w.Id)))
                .Where(x => Shows(x.Waypoint, x.Pin, channels))
                .Select(x => new WaypointMarker(x.Waypoint.Id, x.Waypoint.Name, x.Waypoint.Description, IconText(x.Waypoint.Icon), x.Waypoint.Latitude, x.Waypoint.Longitude,
                    x.Waypoint.ExpiresUtc is { } e ? new DateTimeOffset(DateTime.SpecifyKind(e, DateTimeKind.Utc)).ToUnixTimeMilliseconds() : null,
                    Editable: myNodeNum is { } me && x.Waypoint.IsModifiableBy(me), Locked: x.Waypoint.LockedTo != 0,
                    By: myNodeNum is { } self && x.Waypoint.From == self ? "you" : nameOf(x.Waypoint.From),
                    Places: x.Pin is null ? x.Waypoint.Channel : string.Join(", ", x.Pin.Places.Select(p => p.Peer is { } peer ? nameOf(peer) : p.Channel)),
                    Details: x.Pin?.Places.Any(p => p.State != PinSend.None) == true))
                .ToList();
        }

        var heat = new List<HeatPoint>();
        if (settings.Heatmap)
        {
            foreach (var n in positioned.Values.Where(n => Fresh(n.LastSeen)))
            {
                if (settings.HeatmapMode == HeatmapMode.Snr)
                {
                    if (n.Snr == 0) continue; // 0 = not measured
                    heat.Add(new HeatPoint(n.Latitude, n.Longitude, Math.Clamp((n.Snr + 20) / 30.0, 0, 1))); // -20..10 dB -> 0..1
                }
                else
                {
                    heat.Add(new HeatPoint(n.Latitude, n.Longitude, 1));
                }
            }
        }

        return new MapOverlayPayload(precision, lines, markers, heat);
    }

    /// <summary>
    /// The map shows what is on its checked channels. <paramref name="checkedChannels"/> null = no filter; a packet with no
    /// channel (a direct message) is never on one.
    /// </summary>
    public static bool OnChannels(string? channel, IReadOnlyCollection<string>? checkedChannels)
        => checkedChannels is null || (channel is not null && checkedChannels.Contains(channel));

    /// <summary>A pin shows while one of its channels is checked; one that stands in a message shows always, as a position shared there does.</summary>
    public static bool Shows(MeshWaypoint waypoint, PinEntry? pin, IReadOnlyCollection<string>? checkedChannels)
        => pin is { Places.Count: > 0 } ? pin.Places.Any(p => p.Peer is not null || OnChannels(p.Channel, checkedChannels)) : OnChannels(waypoint.Channel, checkedChannels);

    /// <summary>Waypoint icons are a Unicode code point (0 = default pin).</summary>
    public static string IconText(int codePoint)
        => codePoint > 0 && codePoint <= 0x10FFFF && !(codePoint is >= 0xD800 and <= 0xDFFF) ? char.ConvertFromUtf32(codePoint) : "📍";
}

/// <summary>Overlay visibility, remembered per device (localStorage).</summary>
public sealed class MapOverlayService(IStorageInterop storage, ILogger<MapOverlayService> logger)
{
    public const string StorageKey = "map_overlays";
    private bool _loaded;

    public MapOverlaySettings Settings { get; private set; } = new();
    public event Action? OnChanged;

    public async Task LoadAsync()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            var json = await storage.GetItemAsync(StorageKey).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(json))
                Settings = JsonSerializer.Deserialize<MapOverlaySettings>(json) ?? Settings;
        }
        catch (Exception ex) when (ex is JsonException or JSException)
        {
            logger.LogWarning(ex, "Could not read map overlay settings.");
        }
        OnChanged?.Invoke();
    }

    public async Task UpdateAsync(MapOverlaySettings settings)
    {
        Settings = settings;
        await storage.SetItemAsync(StorageKey, JsonSerializer.Serialize(settings)).ConfigureAwait(false);
        OnChanged?.Invoke();
    }
}
