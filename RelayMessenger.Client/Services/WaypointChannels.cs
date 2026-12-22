namespace RelayMessenger.Client.Services;

/// <summary>Which channel a waypoint goes out on (the editor's dropdown).</summary>
public static class WaypointChannels
{
    /// <summary>
    /// The channel a new waypoint is preselected for: the broadcast channel, otherwise the first channel. Null when there are
    /// no channels. <paramref name="broadcastIndex"/> outside the list counts as none.
    /// </summary>
    public static string? DefaultFor(IReadOnlyList<string> names, int? broadcastIndex)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (broadcastIndex is { } i && i >= 0 && i < names.Count) return names[i];
        return names.Count > 0 ? names[0] : null;
    }

    /// <summary>
    /// The channel shown for a draft: a new waypoint's own pick (or the default), an existing one's stored channel. The
    /// dropdown is locked for an existing waypoint, because edits and deletes go out where it was created.
    /// </summary>
    public static string? Shown(bool isNew, string? picked, string? stored, string? fallback) => isNew ? picked ?? fallback : stored;
}
