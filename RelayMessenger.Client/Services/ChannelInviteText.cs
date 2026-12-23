namespace RelayMessenger.Client.Services;

/// <summary>The wording of the dialogs that share a channel and join one, so tests pin it.</summary>
public static class ChannelInviteText
{
    public const string NoPosition = "This link does not share a position";

    /// <summary>"±360 m" or "precise": how finely the link's position goes out.</summary>
    private static string Level(int wireBits) => wireBits >= PositionPrecision.Precise ? "precise" : PositionPrecision.RadiusLabel(wireBits);

    /// <summary>The share dialog's line: "Includes position sharing: ±360 m", or that the link shares none.</summary>
    public static string Includes(ChannelConfig channel)
        => PositionPrecision.WireBits(channel) is var bits and > PositionPrecision.Off
            ? $"Includes position sharing: {Level(bits)}"
            : NoPosition;

    /// <summary>The share dialog's note for a channel whose key is no secret: a default key, or none at all.</summary>
    public static string OpenChannel(string psk) => ChannelKey.KindOf(psk) == ChannelKeyKind.None
        ? "This channel is not encrypted: anyone on the mesh can read it. The link adds it in one tap."
        : "This channel uses a default key, so anyone on the mesh can already read it. The link adds it in one tap.";

    /// <summary>The note for an offered channel whose link asks for your position, or null when it does not. Joining shares none.</summary>
    public static string? AsksForPosition(ChannelConfig offered)
        => (offered.BroadcastPosition || offered.PositionRequests) && PositionPrecision.OnWireBits(offered.PositionPrecision, offered.Psk) is var bits and > PositionPrecision.Off
            ? $"The link asks for your position in {offered.Name} ({Level(bits)}). It stays off until you turn it on."
            : null;

    // ---- A name that is here with another key (docs/conversation-modes-plan.md §4.2) ----

    public const string Replace = "Replace";

    /// <summary>What the user is asked about: names are unique on a device.</summary>
    public static string OtherKey(string name) => $"{name} is on this device with another key.";

    /// <summary>What "Replace" does to it.</summary>
    public static string WhatReplaceDoes(int channels)
        => channels == 1
            ? "\"Replace\" removes that channel, with its messages on this device, and adds the one from the link."
            : "\"Replace\" removes those channels, with their messages on this device, and adds the ones from the link.";

    /// <summary>The share dialog's line above the link for a radio.</summary>
    public const string RadioLink = "For a radio: open this link in the Meshtastic app, which adds the channel to the radio.";
}
