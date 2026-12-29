namespace RelayMessenger.Client.Options;

/// <summary>
/// Defaults for position sharing (appsettings section <see cref="SectionName"/>). They apply until the
/// user changes them in Settings → Position; the user's saved values then win. Values are clamped to the
/// limits on <see cref="Services.PositionBroadcastSettings"/>.
/// </summary>
public sealed class LocationSharingOptions
{
    public const string SectionName = "LocationSharing";

    /// <summary>The longest we go without broadcasting a position, in minutes.</summary>
    public int IntervalMinutes { get; set; } = Services.PositionBroadcastSettings.DefaultIntervalMinutes;

    /// <summary>Also broadcast when we have moved far enough (Meshtastic smart position).</summary>
    public bool SmartEnabled { get; set; } = true;

    public int SmartMinDistanceMeters { get; set; } = Services.PositionBroadcastSettings.DefaultSmartMinDistanceMeters;

    public int SmartMinIntervalSeconds { get; set; } = Services.PositionBroadcastSettings.DefaultSmartMinIntervalSeconds;

    public Services.PositionBroadcastSettings ToSettings() =>
        new Services.PositionBroadcastSettings(IntervalMinutes, SmartEnabled, SmartMinDistanceMeters, SmartMinIntervalSeconds).Normalize();
}
