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

    // ---- A link that gives history (docs/history-link-plan.md) ----

    public const string FromNowOn = "History from now on.";
    public const string FromNowOnMore = "Whoever opens the link later still gets everything sent after you make it. The channel sees that you shared a link.";
    public const string Creating = "Creating\u2026";
    public static string LinkReady(string time) => $"Link ready, with history from {time}.";
    public const string LinkReadyMore = "Whoever opens it gets everything sent since then.";
    public const string LinkFailed = "The server did not confirm the link, so it would give no history.";
    public const string Asking = "Asking the server whether this channel\u2019s history is stored\u2026";
    public const string NoHistory = "This channel\u2019s history is not stored: whoever opens the link sees what is sent from then on.";
    public const string HistoryNotKnown = "The server does not answer, so this link gives no history. Close this and share again once it does.";

    /// <summary>Whether an offered channel's link asks for your position. Joining shares none.</summary>
    public static bool AsksForPosition(ChannelConfig offered)
        => (offered.BroadcastPosition || offered.PositionRequests) && PositionPrecision.OnWireBits(offered.PositionPrecision, offered.Psk) > PositionPrecision.Off;

    // ---- What the link proposes, after joining (Shared/ChannelJoinOptions) ----

    public static string Joined(IReadOnlyList<string> names) => names is [var one] ? $"You joined {one}" : $"You joined {names.Count} channels";
    public const string Proposes = "The link suggests this. You can change it later in the channel's settings.";

    /// <summary>Under the name field; <paramref name="shortName"/>: the short name made from the name just given.</summary>
    public static string NameNote(string? shortName) => shortName is null ? "What the others in the channel see." : $"Saved. Your short name is {shortName}.";

    private static string Position(ChannelConfig c)
        => PositionPrecision.OnWireBits(c.PositionPrecision, c.Psk) is var bits && bits >= PositionPrecision.Precise ? "precise position" : $"position to {Level(bits)}";

    /// <summary>Before it is on. <paramref name="from"/>: the channel that shares it now, since only one can.</summary>
    public static string WouldShareLocation(ChannelConfig c, string? from)
        => $"Members see your {Position(c)} on the map." + (from is null ? "" : $" It stops in {from}: one channel at a time.");
    public static string SharesLocation(ChannelConfig c) => $"On: members see your {Position(c)}.";
    public const string WaitsForLocation = "Waiting for permission and your location\u2026";
    public const string NoLocation = "No location right now.";

    public static string WouldNotify(bool needsApproval, bool admin) => "When a new message arrives."
        + (!needsApproval ? "" : admin ? " As an admin you approve them for everyone here." : " An admin has to approve them first.");
    public const string Notifies = "On: when a new message arrives.";
    public const string NotifiesOnceApproved = "The admin was asked. They start once approved.";
    public const string WaitsForPermission = "Waiting for permission\u2026";
    public static string NotAllowed(bool blocked)
        => blocked ? "Blocked for this site. Allow notifications in the browser's settings, then try again." : "Not allowed yet. Turn it on to be asked again.";

    // ---- A name that is here with another key (docs/conversation-modes-plan.md §4.2) ----

    public const string Replace = "Replace";
    public const string Replacing = "Replacing\u2026";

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
