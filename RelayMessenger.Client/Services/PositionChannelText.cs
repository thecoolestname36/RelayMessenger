namespace RelayMessenger.Client.Services;

/// <summary>All wording about which channel carries our position, so every screen says the same thing (and tests pin it).</summary>
public static class PositionChannelText
{
    public const string NoChannel = "No channel shares your position";
    public const string PrimaryOnlyOnMap = "RelayMessenger maps show primary-channel positions only.";
    public const string NotSecure = "Not available on a channel that is not securely encrypted";

    /// <summary>The result of switching: "Your position now goes out on "X" instead of "Y"".</summary>
    public static string Switched(string to, string? from)
        => from is null || from == to ? $"Your position now goes out on \"{to}\"" : $"Your position now goes out on \"{to}\" instead of \"{from}\"";

    /// <summary>The question when another channel carries it: "Share your position on "X" instead of "Y"?".</summary>
    public static string SwitchQuestion(string to, string? from)
        => from is null ? $"Share your position on \"{to}\"?" : $"Share your position on \"{to}\" instead of \"{from}\"?";

    /// <summary>"Your position goes out here (approximate ±2.9 km)".</summary>
    public static string GoesOutHere(ChannelConfig c) => $"Your position goes out here ({PositionPrecision.Summary(c.PositionPrecision, c.Psk)})";

    /// <summary>"LongFast · approximate ±2.9 km".</summary>
    public static string Row(ChannelConfig c) => $"{c.Name} · {PositionPrecision.Summary(c.PositionPrecision, c.Psk)}";

    /// <summary>"It goes out approximate (±2.9 km)." / "It goes out precise." (the channel's own precision; switching never changes it).</summary>
    public static string GoesOutAs(ChannelConfig c) => $"It goes out {PositionPrecision.Mode(c.PositionPrecision, c.Psk)}.";
}
