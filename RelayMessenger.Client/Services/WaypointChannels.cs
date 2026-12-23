namespace RelayMessenger.Client.Services;

/// <summary>Which channel a new waypoint is ticked for.</summary>
public static class WaypointChannels
{
    /// <summary>The channel our position goes out on, else the lowest by number; null when there are no channels.</summary>
    public static string? DefaultFor(IReadOnlyList<ChannelConfig> byNumber)
    {
        ArgumentNullException.ThrowIfNull(byNumber);
        return (byNumber.FirstOrDefault(c => c.BroadcastPosition) ?? byNumber.FirstOrDefault())?.Name;
    }
}
