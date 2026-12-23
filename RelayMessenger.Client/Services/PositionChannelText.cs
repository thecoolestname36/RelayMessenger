namespace RelayMessenger.Client.Services;

/// <summary>
/// All wording about which channels carry our position, so every screen says the same thing (and tests pin it).
/// Sharing it by itself (on one channel, the way the user sends there: to its web apps, or on the mesh as well) and answering
/// requests (a node asks over the mesh, we reply; any number of channels the user broadcasts in) are separate things. "Broadcast"
/// is the way to the mesh everywhere in the app, so these texts say "share".
/// </summary>
public static class PositionChannelText
{
    /// <summary>Both switches are off on every channel (B2).</summary>
    public const string NoChannel = "No channel shares your position";

    /// <summary>Location is on, requests are enabled somewhere, and no channel shares it by itself (B1).</summary>
    public const string AnsweringOnly = "Answering requests only";

    /// <summary>"Send now" with nowhere to send it while requests are answered somewhere.</summary>
    public const string NoBroadcastChannel = "Your position goes out on no channel by itself";

    /// <summary>The channel that carries our position is one the user sends Direct in: it goes to the web apps alone.</summary>
    public static string SendsDirect(string name) => $"You send Direct in \"{name}\": your position reaches its web apps, not radios";

    /// <summary>The channel our position is to go out to takes nothing from this connection.</summary>
    public static string CannotWrite(string name) => $"\"{name}\" takes nothing from this device right now, so your position does not go out";

    /// <summary>A position the user asked for, after it was given up. <paramref name="toWeb"/>: it went to the channel's web apps instead.</summary>
    public static string NotSent(BroadcastRefusal refusal, bool toWeb)
    {
        if (refusal == BroadcastRefusal.None) return "Your position was not sent.";
        var why = SendStatusText.Reason(refusal, inMessage: false);
        return toWeb ? $"Radios did not get your position, the web apps did. {why}" : $"Your position was not sent. {why}";
    }

    public const string NotSecure = "Not available on a channel that is not securely encrypted";

    // The channel editor's two switches and the picker.
    public const string ShareTitle = "Share my position";
    public static string ShareSummary(bool onBroadcast)
        => onBroadcast ? "With its members and radios, by itself (one channel at a time)" : "With this channel's members, by itself (one channel at a time)";
    public const string RequestsTitle = "Enable Position Requests";
    public const string RequestsSummary = "Nodes on this channel can ask for your position and get it";
    public const string RequestsLocked = "On while this channel shares your position";
    public const string PickerTitle = "Where your position goes";
    public const string PickerIntro = "Your position goes out by itself on one channel at a time. Each channel keeps its own precision and its own request setting.";
    public const string PickerNone = "Don't share my position by itself on any channel";

    private static string KeepsAnswering(ChannelConfig from) => from.AnswersRequests ? $" \"{from.Name}\" keeps answering requests." : "";

    /// <summary>The editor's note before saving: "Saving moves it here from "X". "X" keeps answering requests." (the last part where X does).</summary>
    public static string SwitchNote(ChannelConfig from) => $"Saving moves it here from \"{from.Name}\".{KeepsAnswering(from)}";

    /// <summary>The result of switching: "Your position now goes to "X" instead of "Y". "Y" keeps answering requests." <paramref name="from"/>: the channel that had it, as it was.</summary>
    public static string Switched(string to, ChannelConfig? from)
        => from is null || from.Name == to ? $"Your position now goes to \"{to}\"." : $"Your position now goes to \"{to}\" instead of \"{from.Name}\".{KeepsAnswering(from)}";

    /// <summary>After choosing None: nothing goes out by itself; channels with requests on keep answering.</summary>
    public static string Stopped(bool anyAnswering)
        => anyAnswering ? "Your position goes out on no channel by itself now. Channels with requests on keep answering them" : NoChannel;

    /// <summary>"shared" / "answering requests" / null (neither): what a channel does with our position.</summary>
    public static string? Role(ChannelConfig c)
        => c.BroadcastPosition ? "shared" : c.AnswersRequests ? "answering requests" : null;

    /// <summary>The pin's CSS classes, green: filled = shares it by itself (with a crosshair: precise), outline = answers requests only; null (no pin) = neither.</summary>
    public static string? PinClass(ChannelConfig c)
        => c.BroadcastPosition ? (IsPrecise(c) ? "pos-precise pos-icon on" : "bi-geo-alt-fill pos-icon on") : c.AnswersRequests ? "bi-geo-alt pos-icon on" : null;

    /// <summary>The thread header's pin: as <see cref="PinClass"/>, and a grey crossed-out one when it does neither.</summary>
    public static string HeaderPinClass(ChannelConfig c) => PinClass(c) ?? "pos-off pos-icon";

    /// <summary>Our exact position goes out on this channel (never on a public key, whatever is stored).</summary>
    public static bool IsPrecise(ChannelConfig c) => PositionPrecision.WireBits(c) >= PositionPrecision.Precise;

    /// <summary>The pin's tooltip, or null when there is no pin: "Shares your position here (approximate ±2.9 km)".</summary>
    public static string? PinTitle(ChannelConfig c)
        => c.BroadcastPosition ? $"Shares your position here ({PositionPrecision.Summary(c.PositionPrecision, c.Psk)})"
         : c.AnswersRequests ? $"Answers position requests here ({PositionPrecision.Summary(c.PositionPrecision, c.Psk)})"
         : null;

    /// <summary>The thread header pill's label: the channel settings, and what it does with our position.</summary>
    public static string SettingsLabel(ChannelConfig c)
        => c.BroadcastPosition ? $"Channel and location settings · shares your {(IsPrecise(c) ? "precise " : "")}position here"
         : c.AnswersRequests ? "Channel and location settings · answers position requests here"
         : "Channel and location settings · does not share your position here";

    /// <summary>"LongFast · shared · approximate ±2.9 km": one line of the Settings → Position summary.</summary>
    public static string Row(ChannelConfig c)
        => Role(c) is { } role ? $"{c.Name} · {role} · {PositionPrecision.Summary(c.PositionPrecision, c.Psk)}" : c.Name;

    /// <summary>The Settings accordion's one-liner: what location sharing is doing right now.</summary>
    public static string Status(bool anyShares, bool broadcasts, bool sharing, string sharingText)
        => !anyShares ? NoChannel : !sharing ? "Not sharing" : broadcasts ? sharingText : AnsweringOnly;

    /// <summary>The picker's line for a channel: "approximate ±2.9 km" while it shares, "Would share approximate (±2.9 km)" otherwise, plus "answers requests".</summary>
    public static string PickerRow(ChannelConfig c)
        => c.BroadcastPosition ? PositionPrecision.Summary(c.PositionPrecision, c.Psk)
         : "Would share " + PositionPrecision.Mode(c.PositionPrecision, c.Psk) + (c.AnswersRequests ? " · answers requests" : "");

    /// <summary>"It goes out approximate (±2.9 km)." / "It goes out precise." (the channel's own precision; switching never changes it).</summary>
    public static string GoesOutAs(ChannelConfig c) => $"It goes out {PositionPrecision.Mode(c.PositionPrecision, c.Psk)}.";
}
