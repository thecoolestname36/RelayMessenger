namespace RelayMessenger.Client.Services;

/// <summary>
/// Which messages of a thread share one sender line (name chip and long name), as in the Meshtastic Android app
/// (<c>isSameGroup</c>): messages in a row from one sender, each within ten minutes of the one before and on the same local day.
/// A line that a link was shared stands between two groups.
/// </summary>
public static class ThreadGroups
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    /// <summary>Whether <paramref name="message"/> continues the group of the message above it (null = none is shown). A new local day (in <paramref name="zone"/>, default local) ends a group.</summary>
    public static bool Continues(ChatMessage? above, ChatMessage message, TimeZoneInfo? zone = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        return above is { IsLinkNote: false } && above.From == message.From && above.IsOutgoing == message.IsOutgoing
            && (message.TimestampUtc - above.TimestampUtc).Duration() <= Window
            && !MessageTimeText.DifferentDays(above.TimestampUtc, message.TimestampUtc, zone);
    }
}
