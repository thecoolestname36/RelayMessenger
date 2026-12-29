namespace RelayMessenger.Client.Options;

/// <summary>
/// The operator's starting channel (appsettings section <see cref="SectionName"/>): what a browser has the first time it
/// runs, or when its saved channels are unreadable, in place of the built-in "DefaultChannel" (default key, position off). A user who already has saved
/// channels keeps them, and changes made in Settings win from then on. Not set (no <see cref="Name"/>): the built-in one.
/// The key is public (the file is served to every browser): use it for a community channel, never a private one.
/// </summary>
public sealed class DefaultChannelOptions
{
    public const string SectionName = "DefaultChannel";

    public string Name { get; set; } = "";

    /// <summary>Base64 key (16 or 32 bytes; "AQ==" = the Meshtastic default key; "" = no encryption).</summary>
    public string Psk { get; set; } = "";

    /// <summary>Our position is broadcast on this channel (which then also answers position requests). Off unless set.</summary>
    public bool BroadcastPosition { get; set; }

    /// <summary>This channel answers position requests. Off unless set (or <see cref="BroadcastPosition"/> is on).</summary>
    public bool PositionRequests { get; set; }

    /// <summary>Position precision in bits (10 to 19, or 32 = precise); capped for the key like any saved value. Default: <see cref="Services.PositionPrecision.DefaultBits"/>.</summary>
    public int? PositionPrecision { get; set; }
}
