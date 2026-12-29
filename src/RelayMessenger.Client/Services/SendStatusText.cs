using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;

namespace RelayMessenger.Client.Services;

/// <summary>Where one of our own messages is on its way to the mesh (the status line on its bubble).</summary>
public enum SendStatus
{
    /// <summary>The other person's device said that it has the message. Beats every other status: it has it, whatever the relay said.</summary>
    Confirmed,
    /// <summary>Waiting in the outbound queue, or just sent.</summary>
    Sending,
    /// <summary>The relay confirmed it. The relay is to us what the mesh is to a radio: its confirmation is our acknowledgment.</summary>
    Delivered,
    /// <summary>It was meant for Broadcast, which was refused, and went Direct: the web apps have it, radios do not. A partial success, neither green nor red.</summary>
    FellBack,
    /// <summary>It went out, once, and the relay did not answer: it may have it or not. The user can send it again; the app does not (user, 2026-12-28).</summary>
    Unconfirmed,
    /// <summary>Given up: the relay refused it. Can be resent.</summary>
    Failed,
    /// <summary>Broadcast was refused, and there is no web app it could go to instead: nobody has it.</summary>
    NotSent,
    /// <summary>Their radio said that it could not take the message (<see cref="Receipt"/>): the reason is in the dialog. Can be resent.</summary>
    NotReceived,
}

/// <summary>What the dialog of a message offers besides Close.</summary>
public enum SendOffer
{
    None,
    /// <summary>Send it again: after a refused Broadcast it goes on Broadcast after all.</summary>
    Resend,
    /// <summary>The same for a message nobody has.</summary>
    TryAgain,
    /// <summary>It can go on Broadcast only once an admin has approved that.</summary>
    AskAdmin,
}

/// <summary>One row of the dialog's table about a refused Broadcast. <paramref name="Good"/>: it went there (true) or not (false); null where that is no question.</summary>
public sealed record SendDetail(string Label, string Value, bool? Good = null);

/// <summary>
/// The status line under your own message and the dialog it opens: what happened to the message, with Close, and Resend when it is not sure to have arrived. The
/// words are close to the Meshtastic Android app's, which says "to mesh": all we know is that the relay has it, so ours say "to relay".
/// The line does not say how a DM went; the dialog does (docs/dm-confirmation-plan.md).
/// For a refused Broadcast (docs/conversation-modes-plan.md §4.5) the dialog says what was intended (<see cref="Details"/>), what happened on
/// each way, and why.
/// </summary>
public static class SendStatusText
{
    /// <param name="failed">Given up, for whatever reason (<see cref="MessageRouterService.IsFailed"/>).</param>
    /// <param name="unconfirmed">... because the relay did not answer (<see cref="MessageRouterService.IsUnconfirmed"/>).</param>
    public static SendStatus Of(ChatMessage message, bool queued, bool failed, bool unconfirmed)
        => message.Receipt == Receipt.Delivered ? SendStatus.Confirmed
            : queued ? SendStatus.Sending
            : failed ? (message.Refused != BroadcastRefusal.None && !message.FellBack ? SendStatus.NotSent : unconfirmed ? SendStatus.Unconfirmed : SendStatus.Failed)
            : message.NotReceived ? SendStatus.NotReceived
            : message.FellBack ? SendStatus.FellBack
            : SendStatus.Delivered;

    /// <param name="message">Ours. In a message to a person only its recipient could say that it arrived, so it is never "delivered"; what went Direct never reached the mesh.</param>
    public static string Title(SendStatus status, ChatMessage message) => status switch
    {
        SendStatus.Confirmed => "Delivered to recipient",
        SendStatus.Sending => "Sending...",
        SendStatus.FellBack => "Broadcast failed, sent Direct",
        SendStatus.Unconfirmed => "Unconfirmed",
        SendStatus.Failed => message.Mode == DeliveryMode.Direct ? "Failed to deliver" : "Failed to deliver to relay",
        SendStatus.NotSent => "Not sent",
        SendStatus.NotReceived => "Not received",
        _ => message.IsMessage ? "Relayed, not confirmed by recipient" : message.Mode == DeliveryMode.Direct ? "Relayed" : "Delivered to relay",
    };

    /// <summary>
    /// The dialog's lines: why, then, in a DM that went out, how it went. <paramref name="peerName"/> names the other person.
    /// </summary>
    public static IReadOnlyList<string> Lines(SendStatus status, ChatMessage message, string peerName = "")
    {
        var lines = new List<string>();
        switch (status)
        {
            case SendStatus.Confirmed:
                lines.Add($"{peerName}'s device has this message.");
                if (message.Refused == BroadcastRefusal.None) lines.Add(SentName(message.Mode));
                break;
            case SendStatus.Sending:
                lines.Add("Without a connection it waits for one. It goes out once: when the relay does not answer, the message says so and you can send it again.");
                break;
            case SendStatus.Unconfirmed:
                lines.Add("The relay did not answer, so it may have this message or not. Resend sends it once more, whether it arrived or not.");
                break;
            case SendStatus.Failed:
                lines.Add("The relay did not take this message. You can send it again.");
                break;
            case SendStatus.NotReceived:
                lines.Add(NotReceivedReason(message.Receipt, peerName));
                break;
            case SendStatus.Delivered:
                lines.Add(message.IsMessage ? "The relay has this message. Whether the recipient got it is not known." : "The relay has this message and passed it on.");
                if (message.IsMessage) lines.Add(SentName(message.Mode));
                break;
        }
        if (message.Refused != BroadcastRefusal.None) lines.Add(Reason(message.Refused, message.IsMessage));
        return lines;
    }

    /// <summary>Why their radio did not take it, in one sentence.</summary>
    public static string NotReceivedReason(Receipt receipt, string peerName)
        => receipt == Receipt.NeedsKey ? $"{peerName} does not have your key yet." : $"{peerName} could not read this message.";

    /// <summary>Why Broadcast was refused, in one sentence.</summary>
    public static string Reason(BroadcastRefusal refusal, bool inMessage) => refusal == BroadcastRefusal.Unchecked
        ? "The server could not check the approval."
        : $"Broadcast is no longer approved for this {(inMessage ? "conversation" : "channel")}.";

    /// <summary>What was intended and what happened on each way, for a message whose Broadcast was refused; empty for every other one.</summary>
    /// <param name="status">What became of it: while the Direct copy is on its way, or when it was given up, the web apps do not have it.</param>
    public static IReadOnlyList<SendDetail> Details(SendStatus status, ChatMessage message)
    {
        if (message.Refused == BroadcastRefusal.None) return [];
        var web = status switch
        {
            SendStatus.FellBack or SendStatus.Confirmed => new SendDetail("Web apps", "Sent", true),
            SendStatus.Sending => new SendDetail("Web apps", "Sending..."),
            _ => new SendDetail("Web apps", "Not sent", false),
        };
        return [new SendDetail("Sent as", nameof(DeliveryMode.Broadcast)), web, new SendDetail("Radios", "Not sent", false)];
    }

    /// <summary>What the dialog offers. <paramref name="onBroadcast"/>: what the user sends there now goes on the air (<see cref="MessageRouterService.SendsOnBroadcast"/>).</summary>
    /// <param name="approval">How far an admin has approved Broadcast there; null on a relay that does not ask.</param>
    public static SendOffer Offer(SendStatus status, bool onBroadcast, ApprovalState? approval)
    {
        var asks = approval is not (null or ApprovalState.Approved);
        return status switch
        {
            SendStatus.Unconfirmed or SendStatus.Failed or SendStatus.NotReceived => SendOffer.Resend,
            SendStatus.FellBack => onBroadcast ? SendOffer.Resend : asks ? SendOffer.AskAdmin : SendOffer.None, // approved, but the user sends Direct now: it went that way
            SendStatus.NotSent => onBroadcast || !asks ? SendOffer.TryAgain : SendOffer.AskAdmin,
            _ => SendOffer.None,
        };
    }

    /// <summary>The button's word; null for no button.</summary>
    public static string? OfferLabel(SendOffer offer, bool admin = false) => offer switch
    {
        SendOffer.Resend => "Resend",
        SendOffer.TryAgain => "Try again",
        SendOffer.AskAdmin => BroadcastApprovalText.ButtonLabel(admin),
        _ => null,
    };

    /// <summary>"Sent Direct" or "Sent as Broadcast": a line of the dialog.</summary>
    public static string SentName(DeliveryMode mode) => mode == DeliveryMode.Direct ? "Sent Direct" : "Sent as Broadcast";

    /// <summary>The value of <c>data-mode</c> on a message's status line and on a thread's settings button.</summary>
    public static string DataMode(DeliveryMode mode) => mode == DeliveryMode.Direct ? "direct" : "broadcast";

    public static string Icon(SendStatus status) => status switch
    {
        SendStatus.Confirmed => "bi-person-check-fill",
        SendStatus.Sending => "bi-cloud-arrow-up conv-status-queued",
        SendStatus.FellBack => "bi-exclamation-triangle",
        SendStatus.Unconfirmed => "bi-question-circle-fill",
        SendStatus.Failed or SendStatus.NotSent or SendStatus.NotReceived => "bi-exclamation-circle-fill conv-status-failed",
        _ => "bi-cloud-check-fill",
    };

    /// <summary>The words go red and bold: it did not arrive.</summary>
    public static bool IsFailure(SendStatus status) => status is SendStatus.Failed or SendStatus.NotSent or SendStatus.NotReceived;
}

/// <summary>The words about an admin's approval for Broadcast (docs/conversation-modes-plan.md §6).</summary>
public static class BroadcastApprovalText
{
    public const string Ask = "Ask the admin";
    public const string AskAgain = "Ask again";
    public const string Waiting = "Waiting for approval";
    public const string Denied = "Not approved by the admin";

    /// <summary>The word for asking: an admin's own request is approved at once, so it says "Approve".</summary>
    public static string ButtonLabel(bool admin) => admin ? ApprovalText.Approve : Ask;

    /// <summary>What stands in the way of Broadcast, or null once it is approved.</summary>
    public static string? State(ApprovalState approval) => approval switch
    {
        ApprovalState.Approved => null,
        ApprovalState.Pending => Waiting,
        ApprovalState.Denied => Denied,
        _ => "Broadcast needs an admin's approval",
    };

    /// <summary>The button that asks; null while a request waits, or when there is nothing to ask for.</summary>
    public static string? Button(ApprovalState approval, bool admin = false) => approval switch
    {
        ApprovalState.Approved or ApprovalState.Pending => null,
        ApprovalState.Denied when !admin => AskAgain,
        _ => ButtonLabel(admin),
    };

    // ---- The row of Broadcast in a conversation's settings (docs/conversation-modes-plan.md §6, §9) ----

    public const string Title = "Broadcast";
    public const string ApprovedChannel = "Members may send on the air here.";

    public static string ApprovedMessage(string name) => $"Your messages to {name} go over the mesh.";

    /// <summary>"You asked at 9:38 AM, for number 2.": <paramref name="at"/> in words, null when this device did not ask.</summary>
    public static string Asked(string who, string? at, int? number)
        => at is null ? $"{Waiting}." : $"{who} asked at {at}{(number is { } n ? $", for number {n}" : "")}.";

    /// <summary>What a member reads while there is no yes. A channel goes on sending Direct; a message with a radio cannot be answered.</summary>
    public static string NotYet(ApprovalState state, string? name, bool message, string? at, int? number) => (state, message) switch
    {
        (ApprovalState.Pending, false) => $"{Asked("You", at, number)} You send Direct until it is approved.",
        (ApprovalState.Pending, true) => Asked("You", at, number),
        (ApprovalState.Denied, false) => $"{Denied}. You send Direct here.",
        (ApprovalState.Denied, true) => $"{Denied}.",
        (_, false) => "Needs the admin's approval. You send Direct until then.",
        _ => $"You can read what {name} writes, but not answer yet.",
    };
}

/// <summary>Why nothing can be written to a person right now, in the composer's place (<see cref="SendBlock"/>).</summary>
public static class SendBlockText
{
    /// <summary>The relay asks for approvals and the app has no address of Relay Services (<see cref="MessageRouterService.CannotAskForBroadcast"/>).</summary>
    public const string CannotAsk = "Broadcast needs an admin's approval on this server, and this app does not know where to ask for it.";

    /// <summary>No connection since the page loaded (<see cref="IMqttService.RelayUnknown"/>): whether this relay asks for approvals is not known.</summary>
    public const string RelayUnknown = "The app has not reached the server yet, so it cannot tell whether Broadcast needs an admin's approval here. Choose again once it is connected.";

    public static string? Of(SendBlock block, string name) => block switch
    {
        SendBlock.NoKey => "Waiting for this node's NODEINFO (public key) before you can message it",
        SendBlock.NotApproved => $"Messages to {name} go over the mesh. An admin has to approve that.",
        SendBlock.DoesNotKnowUs => $"{name} does not know you yet. Send on Broadcast in a channel it is on.",
        _ => null,
    };
}

/// <summary>What "Announce node" did, one line for each channel.</summary>
public static class AnnounceText
{
    public const string Nowhere = "There is no channel you can send in on this connection.";

    public static string Line(AnnounceLine line)
    {
        var how = line.Refused != BroadcastRefusal.None ? "Broadcast failed, sent Direct" : line.Mode == DeliveryMode.Direct ? "sent Direct, to web apps" : "sent on Broadcast";
        var said = line.State switch
        {
            AnnounceState.Waiting => "sending...",
            AnnounceState.Failed => "not confirmed",
            _ => how,
        };
        return $"{line.Channel}: {said}{(line.Refused != BroadcastRefusal.None ? $". {SendStatusText.Reason(line.Refused, false)}" : "")}";
    }
}

/// <summary>The texts of the thread that are not about one message: composer, request, header, "Join link".</summary>
public static class ThreadText
{
    public const string Placeholder = "Type a message";

    /// <summary>In a DM the user may write to, where an empty Send opens share mode.</summary>
    public const string PlaceholderOrShare = "Type a message or send location";

    /// <summary>In the composer's place while a request waits.</summary>
    public static string RequestNote(string name) => $"{name} is not in your conversations yet.";

    /// <summary>The label of a DM's settings pill: the mode first, then what <paramref name="more"/> says (history, notifications; empty or starting with " · ").</summary>
    public static string DirectPillLabel(DeliveryMode mode, string more) => $"Message settings · {mode}{more}";

    /// <summary>The line where the history of a channel link begins; <paramref name="name"/>: who shared it, null for us.</summary>
    public static string LinkShared(string? name) => $"{name ?? "You"} shared a link";
    public const string LinkHistory = "Its history starts here";

    public const string JoinTitle = "Join a channel or add a contact from a link";
    public const string JoinPrompt = "Paste a channel or contact link from RelayMessenger, or a channel link from a Meshtastic app (meshtastic.org/e/#…).";
    public const string JoinLabel = "Link";
}
