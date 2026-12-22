using System.Text;
using RelayMessenger.Client.Services.Direct;

namespace RelayMessenger.Client.Services;

/// <summary>Where one of our own messages is on its way to the mesh (the status line on its bubble).</summary>
public enum SendStatus
{
    /// <summary>The other person's device said that it has the message. Beats every other status: it has it, whatever the relay said.</summary>
    Confirmed,
    /// <summary>Waiting in the outbound queue, or sent and not confirmed yet.</summary>
    Sending,
    /// <summary>The relay confirmed it. The relay is to us what the mesh is to a radio: its confirmation is our acknowledgment.</summary>
    Delivered,
    /// <summary>Given up: the relay refused it or never confirmed it. Can be resent.</summary>
    Failed,
    /// <summary>Their device said that it could not take the message (<see cref="Receipt"/>): the reason is in the dialog. Can be resent.</summary>
    NotReceived,
}

/// <summary>
/// The status line under your own message and the dialog it opens, in the Meshtastic Android app's words: what happened to the
/// message, with Close, and Resend when it failed. The line does not say how a DM went; the dialog does (docs/dm-confirmation-plan.md).
/// </summary>
public static class SendStatusText
{
    public static SendStatus Of(bool queued, bool failed, Receipt receipt = Receipt.None)
        => receipt == Receipt.Delivered ? SendStatus.Confirmed
            : queued ? SendStatus.Sending
            : failed ? SendStatus.Failed
            : receipt.IsRefusal() ? SendStatus.NotReceived
            : SendStatus.Delivered;

    /// <param name="dm">A direct message: only its recipient could say that it arrived, so it is never "delivered".</param>
    /// <param name="mode">The message's own mode; matters in a DM only.</param>
    public static string Title(SendStatus status, bool dm, DeliveryMode mode = DeliveryMode.Broadcast) => status switch
    {
        SendStatus.Confirmed => "Delivered to recipient",
        SendStatus.Sending => "Sending...",
        SendStatus.Failed => dm && mode == DeliveryMode.Direct ? "Failed to deliver" : "Failed to deliver to mesh",
        SendStatus.NotReceived => "Not received",
        _ => dm ? "Relayed, not confirmed by recipient" : "Delivered to mesh",
    };

    /// <summary>
    /// The dialog's lines: why, then, in a DM that went out, how it went. <paramref name="peerName"/> names the other person;
    /// <paramref name="receipt"/> is what their device said, which picks the reason of a refusal;
    /// <paramref name="ownSwitchOff"/> is the user's own Direct switch for that DM; <paramref name="tooLong"/> is
    /// <see cref="TooLongForBroadcast"/>.
    /// </summary>
    public static IReadOnlyList<string> Lines(SendStatus status, bool dm, DeliveryMode mode = DeliveryMode.Broadcast, string peerName = "", bool ownSwitchOff = false, bool tooLong = false, Receipt receipt = Receipt.None)
    {
        var lines = new List<string>();
        switch (status)
        {
            case SendStatus.Confirmed:
                lines.Add($"{peerName}'s device has this message.");
                lines.Add(SentName(mode));
                break;
            case SendStatus.Sending:
                lines.Add("Not confirmed by the relay yet. Without a connection it waits for one; once it went out, it is given up after about 30 seconds and you can send it again.");
                break;
            case SendStatus.Failed:
                lines.Add("The relay did not confirm this message. You can send it again.");
                break;
            case SendStatus.NotReceived:
                switch (receipt)
                {
                    case Receipt.NeedsKey:
                        lines.Add($"{peerName} does not have your key yet.");
                        break;
                    case Receipt.Unreadable:
                        lines.Add($"{peerName} could not read this message.");
                        break;
                    default:
                        lines.Add($"{peerName}'s app uses Direct and dropped this message.");
                        if (ownSwitchOff && !tooLong) lines.Add("Turn Direct on to reach their app.");
                        break;
                }
                break;
            default:
                lines.Add(dm ? "The relay has this message. Whether the recipient got it is not known." : "The relay has this message and passed it on.");
                if (dm) lines.Add(SentName(mode));
                break;
        }
        if (tooLong && CanResend(status, false)) lines.Add(TooLongLine);
        return lines;
    }

    public const string TooLongLine = "This message is too long for Broadcast (200 bytes). Turn Direct on to send it again.";

    /// <summary>The text would now go as Broadcast and is over what Broadcast carries: it cannot be sent again until Direct is on.</summary>
    public static bool TooLongForBroadcast(string text, DeliveryMode currentMode)
        => currentMode == DeliveryMode.Broadcast && Encoding.UTF8.GetByteCount(text) > MessageRouterService.TextLimit(DeliveryMode.Broadcast);

    /// <summary>"Sent Direct" or "Sent as Broadcast": a line of the dialog.</summary>
    public static string SentName(DeliveryMode mode) => mode == DeliveryMode.Direct ? "Sent Direct" : "Sent as Broadcast";

    /// <summary>The value of <c>data-mode</c> on the status line: only a DM has one.</summary>
    public static string? DataMode(bool dm, DeliveryMode mode) => dm ? mode == DeliveryMode.Direct ? "direct" : "broadcast" : null;

    public static string Icon(SendStatus status) => status switch
    {
        SendStatus.Confirmed => "bi-person-check-fill",
        SendStatus.Sending => "bi-cloud-arrow-up conv-status-queued",
        SendStatus.Failed or SendStatus.NotReceived => "bi-exclamation-circle-fill conv-status-failed",
        _ => "bi-cloud-check-fill",
    };

    /// <summary>The words go red and bold: it did not arrive.</summary>
    public static bool IsFailure(SendStatus status) => status is SendStatus.Failed or SendStatus.NotReceived;

    /// <summary>
    /// Only a message that failed or was not received can be resent (Android: only an error status is retryable), and not while
    /// it is too long for the mode it would now go in.
    /// </summary>
    public static bool CanResend(SendStatus status, bool tooLong = false) => IsFailure(status) && !tooLong;
}

/// <summary>The texts of the thread that are not about one message: composer, request, header, "Join link".</summary>
public static class ThreadText
{
    public const string Placeholder = "Type a message";

    /// <summary>In a DM the user may write to, where an empty Send opens share mode.</summary>
    public const string PlaceholderOrShare = "Type a message or send location";

    /// <summary>The longest text the composer takes, in bytes: Direct 2,000, Broadcast and channels 200.</summary>
    public static int Limit(bool dm, DeliveryMode mode) => MessageRouterService.TextLimit(dm ? mode : DeliveryMode.Broadcast);

    /// <summary>In the composer's place while a request waits.</summary>
    public static string RequestNote(string name) => $"{name} is not in your conversations yet.";

    /// <summary>The label of a DM's settings pill: the mode first, then what <paramref name="more"/> says (history, notifications; empty or starting with " · ").</summary>
    public static string DirectPillLabel(DeliveryMode mode, string more) => $"Direct message settings · {mode}{more}";

    public const string JoinTitle = "Join a channel or add a contact from a link";
    public const string JoinPrompt = "Paste a channel or contact link from RelayMessenger, or a channel link from a Meshtastic app (meshtastic.org/e/#…).";
    public const string JoinLabel = "Link";
}
