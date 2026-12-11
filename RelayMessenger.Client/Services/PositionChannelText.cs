namespace RelayMessenger.Client.Services;

/// <summary>
/// All wording about which channels carry our position, so every screen says the same thing (and tests pin it).
/// Broadcasting (our position goes out by itself, on one channel) and answering requests (a node asks, we reply; any
/// number of channels) are separate things.
/// </summary>
public static class PositionChannelText
{
    /// <summary>Both switches are off on every channel (B2).</summary>
    public const string NoChannel = "No channel shares your position";

    /// <summary>Location is on, requests are enabled somewhere, and no channel broadcasts (B1).</summary>
    public const string AnsweringOnly = "Answering requests only";

    /// <summary>"Send now" with nothing to broadcast on while requests are enabled somewhere.</summary>
    public const string NoBroadcastChannel = "No channel broadcasts your position";

    public const string NotSecure = "Not available on a channel that is not securely encrypted";

    // The channel editor's two switches and the picker.
    public const string BroadcastTitle = "Broadcast Position";
    public const string BroadcastSummary = "Your position goes out on this channel by itself (one channel at a time)";
    public const string RequestsTitle = "Enable Position Requests";
    public const string RequestsSummary = "Nodes on this channel can ask for your position and get it";
    public const string RequestsLocked = "On while this channel broadcasts your position";
    public const string PickerTitle = "Broadcast position channel";
    public const string PickerIntro = "Your position is broadcast on one channel at a time. Each channel keeps its own precision and its own request setting.";
    public const string PickerNone = "Don't broadcast my position on any channel";

    /// <summary>The editor's note before saving: "Saving moves broadcasting here from "X". "X" keeps answering requests."</summary>
    public static string SwitchNote(string from)
        => $"Saving moves broadcasting here from \"{from}\". \"{from}\" keeps answering requests.";

    /// <summary>The result of switching: "Now broadcasting your position on "X" instead of "Y". "Y" keeps answering requests".</summary>
    public static string Switched(string to, string? from)
        => from is null || from == to
            ? $"Now broadcasting your position on \"{to}\""
            : $"Now broadcasting your position on \"{to}\" instead of \"{from}\". \"{from}\" keeps answering requests";

    /// <summary>After choosing None: nothing is broadcast; channels with requests on keep answering.</summary>
    public static string Stopped(bool anyAnswering)
        => anyAnswering ? "No channel broadcasts your position now. Channels with requests on keep answering them" : NoChannel;

    /// <summary>"broadcasting" / "answering requests" / null (both switches off): what a channel does with our position.</summary>
    public static string? Role(ChannelConfig c)
        => c.BroadcastPosition ? "broadcasting" : c.PositionRequests ? "answering requests" : null;

    /// <summary>The pin's CSS classes: filled = broadcasts, outline = answers requests only, null (no pin) = both off.</summary>
    public static string? PinClass(ChannelConfig c)
        => c.BroadcastPosition ? "bi-geo-alt-fill pos-icon on" : c.PositionRequests ? "bi-geo-alt pos-icon" : null;

    /// <summary>The pin's tooltip, or null when there is no pin: "Broadcasts your position here (approximate ±2.9 km)".</summary>
    public static string? PinTitle(ChannelConfig c)
        => c.BroadcastPosition ? $"Broadcasts your position here ({PositionPrecision.Summary(c.PositionPrecision, c.Psk)})"
         : c.PositionRequests ? $"Answers position requests here ({PositionPrecision.Summary(c.PositionPrecision, c.Psk)})"
         : null;

    /// <summary>The thread header pill's label: the channel settings, and what it does with our position.</summary>
    public static string SettingsLabel(ChannelConfig c)
        => c.BroadcastPosition ? "Channel and location settings · broadcasts your position here"
         : c.PositionRequests ? "Channel and location settings · answers position requests here"
         : "Channel and location settings";

    /// <summary>"LongFast · broadcasting · approximate ±2.9 km": one line of the Settings → Position summary.</summary>
    public static string Row(ChannelConfig c)
        => Role(c) is { } role ? $"{c.Name} · {role} · {PositionPrecision.Summary(c.PositionPrecision, c.Psk)}" : c.Name;

    /// <summary>The Settings accordion's one-liner: what location sharing is doing right now.</summary>
    public static string Status(bool anyShares, bool broadcasts, bool sharing, string sharingText)
        => !anyShares ? NoChannel : !sharing ? "Not sharing" : broadcasts ? sharingText : AnsweringOnly;

    /// <summary>The picker's line for a channel: "approximate ±2.9 km" while it broadcasts, "Would broadcast approximate (±2.9 km)" otherwise, plus "answers requests".</summary>
    public static string PickerRow(ChannelConfig c)
    {
        var text = c.BroadcastPosition ? PositionPrecision.Summary(c.PositionPrecision, c.Psk) : "Would broadcast " + PositionPrecision.Mode(c.PositionPrecision, c.Psk);
        return c.PositionRequests && !c.BroadcastPosition ? text + " · answers requests" : text;
    }

    /// <summary>"It goes out approximate (±2.9 km)." / "It goes out precise." (the channel's own precision; switching never changes it).</summary>
    public static string GoesOutAs(ChannelConfig c) => $"It goes out {PositionPrecision.Mode(c.PositionPrecision, c.Psk)}.";

    // The first-run banner (LocationPrompt): what enabling location does, said separately for broadcasting and answering.

    /// <summary>Broadcasting on a channel (it answers requests there too).</summary>
    public static string PromptBroadcast(ChannelConfig c)
        => $"You'll show on the mesh map for everyone on \"{c.Name}\" ({PositionPrecision.Summary(c.PositionPrecision, c.Psk)}), and nodes there can ask for your position. Change it any time in Settings → Position.";

    /// <summary>Requests enabled somewhere, no broadcast channel.</summary>
    public static string PromptAnswering(IEnumerable<ChannelConfig> channels)
        => $"Nodes on {string.Join(", ", channels.Where(c => c.PositionRequests).Select(c => $"\"{c.Name}\""))} can ask for your position and get it. Nothing is broadcast until you pick a broadcast channel in Settings → Position.";

    /// <summary>Both switches off everywhere.</summary>
    public const string PromptNone = "No channel shares your position yet: turn on Broadcast Position or Enable Position Requests on a channel in Settings → Channels. Nothing is sent until you do.";
}
