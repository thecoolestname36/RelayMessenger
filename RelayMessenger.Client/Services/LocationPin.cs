namespace RelayMessenger.Client.Services;

/// <summary>Whether our location works: the colour of the header's pin and of the Settings switch.</summary>
public enum LocationSignal
{
    /// <summary>Grey: the user switched sharing off, or never set anything up that wants it.</summary>
    Off,
    /// <summary>Green: we have our location.</summary>
    Working,
    /// <summary>Yellow: sharing is on and waits for a location: the permission, the first fix, or one that dropped out a moment ago.</summary>
    Looking,
    /// <summary>Red: something is set up to share our location, but there is none.</summary>
    Problem,
}

/// <summary>The most any channel shares: the shape of the header's pin.</summary>
public enum LocationReach
{
    None,
    /// <summary>Position requests are answered, nothing is broadcast.</summary>
    Requests,
    Broadcast,
    /// <summary>Our exact position is broadcast.</summary>
    Precise,
}

/// <summary>The thin bar under the header: red (<paramref name="Problem"/>) or green, and what it says.</summary>
public sealed record LocationBarState(bool Problem, string Text);

/// <summary>The header's location pin, the bar that points at it and the words of the Settings switch, in one place so they agree.</summary>
public static class LocationPin
{
    public static LocationReach Reach(ChannelService channels)
        => channels.BroadcastChannel is { } c ? (PositionChannelText.IsPrecise(c) ? LocationReach.Precise : LocationReach.Broadcast)
            : channels.AnySharesPosition ? LocationReach.Requests : LocationReach.None;

    /// <summary>Hollow, filled, or filled with a crosshair; crossed out when sharing is off.</summary>
    public static string Icon(LocationSignal signal, LocationReach reach) => (reach, signal) switch
    {
        (LocationReach.Precise, LocationSignal.Off) => "pos-precise-off",
        (LocationReach.Precise, _) => "pos-precise",
        (LocationReach.Broadcast, LocationSignal.Off) => "pos-fill-off",
        (LocationReach.Broadcast, _) => "bi-geo-alt-fill",
        (_, LocationSignal.Off) => "pos-off",
        _ => "bi-geo-alt",
    };

    public static string CssClass(LocationSignal signal) => signal switch
    {
        LocationSignal.Working => "ok",
        LocationSignal.Looking => "wait",
        LocationSignal.Problem => "off",
        _ => "idle",
    };

    /// <summary>The sidebar's label.</summary>
    public static string Short(LocationSignal signal) => signal switch
    {
        LocationSignal.Working => "Location on",
        LocationSignal.Looking => "Finding location",
        LocationSignal.Problem => "Location not shared",
        _ => "Location off",
    };

    public static string Title(LocationSignal signal, LocationReach reach)
    {
        var what = signal switch
        {
            LocationSignal.Working => reach switch
            {
                LocationReach.Precise => "Location is on: your precise position is broadcast",
                LocationReach.Broadcast => "Location is on: your approximate position is broadcast",
                LocationReach.Requests => "Location is on: position requests are answered, nothing is broadcast",
                _ => "Location is on, but no channel shares it",
            },
            LocationSignal.Looking => "Looking for your location",
            LocationSignal.Problem => "Your location is not being shared",
            _ => "Location sharing is off",
        };
        return what + ". Open location settings.";
    }

    /// <summary>The thin bar under the header: why the pin is red, or (grey, nothing set up yet) that location can be shared.</summary>
    public static string BarText(LocationSignal signal, LocationStatus status, bool sharing, LocationAvailability availability)
        => availability == LocationAvailability.Insecure ? "Location needs a secure (HTTPS) connection."
            : availability == LocationAvailability.NoBrowserSupport ? "This browser has no location support."
            : signal != LocationSignal.Problem ? "You can share your location on the map."
            : status == LocationStatus.Blocked ? "Your browser blocks location for this site."
            : status == LocationStatus.Unavailable ? "Your device's location is off or unavailable."
            : sharing ? "Can't find your location."
            : "You're not sharing your location.";

    /// <summary>The question after joining or adding a channel that shares our position while location does not work.</summary>
    public static string AskText(ChannelConfig c)
    {
        var how = PositionChannelText.IsPrecise(c) ? "precise" : "approximate";
        var does = c.BroadcastPosition ? $"broadcast your {how} position and answer position requests" : $"answer requests for your {how} position";
        return $"\"{c.Name}\" is set to {does}, but this device isn't sharing its location. Your browser and device may ask for permission.";
    }

    public const string SwitchSummary = "Use this device's location: broadcast it and answer position requests, on the channels you choose";

    /// <summary>The line under "Share my location": what it does, what it waits for, or what went wrong and what to do.</summary>
    /// <param name="hadFix">A location came since sharing was switched on.</param>
    public static string SwitchNote(LocationSignal signal, LocationStatus status, bool sharing, bool hadFix, string? error, LocationAvailability availability)
    {
        if (availability != LocationAvailability.Available || signal is LocationSignal.Working or LocationSignal.Off) return SwitchSummary; // unavailable: said below
        if (signal == LocationSignal.Looking)
            return hadFix ? "Your location dropped out. Looking for it again\u2026" : "Waiting for your browser's permission and a first location\u2026";
        if (status == LocationStatus.Blocked)
            return "Your browser blocks location for this site and won't ask again (it also does that after its question was closed a few times). Allow it as described here, then turn this " + (sharing ? "off and on again." : "on again.");
        if (sharing) return $"{error} It comes back by itself once there is a location.";
        return error is null
            ? "Location is off, so nobody sees you. Turn this on: your browser and device will ask for permission."
            : $"{error} Then turn this on again.";
    }
}
