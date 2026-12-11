namespace RelayMessenger.Client.Services;

/// <summary>Our own current fix, as the browser gave it (full precision).</summary>
public sealed record OwnFix(double Latitude, double Longitude, double? Altitude, DateTime ReceivedUtc);

/// <summary>
/// Where this device is right now, for the services that must not depend on <see cref="LocationSharingService"/> (which
/// depends on the router): the router answers position requests and adds our position to our own requests from it, and
/// the map draws our own pin from it. <see cref="Current"/> is set only while location is on in the app and allowed by the
/// browser, and is cleared when either goes off; it is any fix from this page load (firmware: any fix since boot).
/// </summary>
public sealed class OwnLocation
{
    private OwnFix? _current;

    /// <summary>The latest fix while location sharing is on and allowed; null otherwise.</summary>
    public OwnFix? Current => _current;

    /// <summary>Raised when <see cref="Current"/> changes (a new fix, or cleared).</summary>
    public event Action? OnChanged;

    public void Set(OwnFix fix)
    {
        ArgumentNullException.ThrowIfNull(fix);
        _current = fix;
        OnChanged?.Invoke();
    }

    public void Clear()
    {
        if (_current is null) return;
        _current = null;
        OnChanged?.Invoke();
    }
}
