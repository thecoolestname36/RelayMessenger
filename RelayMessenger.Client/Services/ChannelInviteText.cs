namespace RelayMessenger.Client.Services;

/// <summary>All wording about the position settings an invite link carries (share dialog and join dialog), so tests pin it.</summary>
public static class ChannelInviteText
{
    public const string TurnsOff = "Position sharing will turn off on this channel";
    public const string NoPosition = "This link does not share a position";

    /// <summary>"±360 m" or "precise": how finely the link's position goes out.</summary>
    private static string Level(int wireBits) => wireBits >= PositionPrecision.Precise ? "precise" : PositionPrecision.RadiusLabel(wireBits);

    /// <summary>The share dialog's line: "Includes position sharing: ±360 m", or that the link shares none.</summary>
    public static string Includes(ChannelConfig channel)
        => PositionPrecision.WireBits(channel) is var bits and > PositionPrecision.Off
            ? $"Includes position sharing: {Level(bits)}"
            : NoPosition;

    /// <summary>
    /// The join dialog's warning for one offered channel, or null when joining changes nothing about sharing.
    /// <paramref name="saved"/> is the channel the link will change (null for a new one).
    /// </summary>
    public static string? Warning(ChannelConfig offered, ChannelConfig? saved)
    {
        var bits = PositionPrecision.WireBits(offered);
        if (bits > PositionPrecision.Off) return $"This channel will share your position ({Level(bits)})";
        if (saved is null || !saved.SharesPosition) return null;
        return saved.BroadcastPosition
            ? $"{TurnsOff}, and your position will no longer be broadcast"
            : TurnsOff;
    }
}
