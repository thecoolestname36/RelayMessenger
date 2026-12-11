namespace RelayMessenger.Client.Services;

/// <summary>
/// Which messages of a thread share one sender line (name chip and long name), as in the Meshtastic Android app
/// (<c>isSameGroup</c>): messages in a row from one sender, each within ten minutes of the one before.
/// </summary>
public static class ThreadGroups
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    /// <summary>Whether <paramref name="message"/> continues the group of the message above it (null = none is shown).</summary>
    public static bool Continues(ChatMessage? above, ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return above is not null && above.From == message.From && above.IsOutgoing == message.IsOutgoing
            && (message.TimestampUtc - above.TimestampUtc).Duration() <= Window;
    }
}
