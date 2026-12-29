using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;

namespace RelayMessenger.Client.Services;

/// <summary>The words of "How you send" in a channel's settings (docs/conversation-modes-plan.md §4.2), and of what stands in Direct's way.</summary>
public static class ChannelSendingText
{
    public const string Title = "How you send";
    public const string Direct = "Direct";
    public const string Broadcast = "Broadcast";
    public const string DirectSummary = "To its members' web apps";
    public const string BroadcastSummary = "To radios and all its members";
    public const string AlsoRadios = "Broadcast also reaches radios.";
    public const string Footer = "This is for what you send only. You read every member, whichever way each of them sends.";

    // ---- The dialog that says what Broadcast means ----

    public const string DialogTitle = "Send on Broadcast";
    public const string ApproveTitle = "Approve Broadcast";

    /// <summary>Under <see cref="AlsoRadios"/>, where this relay asks and there is no yes.</summary>
    public static string WhoApproves(bool admin) => admin ? "You approve it for everyone in the channel." : "It needs the admin's approval.";

    /// <summary>What happens on confirming, where this relay asks and there is no yes.</summary>
    public static string ConfirmNote(bool admin) => admin
        ? "You are an admin: this approves Broadcast for everyone in this channel."
        : "The admin has to approve it. Until then you go on sending Direct.";

    /// <summary>Broadcast is chosen while a request waits for the admin's answer.</summary>
    public const string AlreadyAsked = "The admin was asked and has not answered yet. Until then you go on sending Direct.";

    public static string ConfirmLabel(bool approval, bool admin) => !approval ? Confirm : admin ? "Approve and send" : ApprovalText.Ask;

    /// <summary>What Broadcast means, before the user confirms it.</summary>
    public static string Warning(string? psk) => ChannelKey.KindOf(psk) == ChannelKeyKind.Secret
        ? "Radios and everyone on this server can see that you send something here, not what it says."
        : "Radios and everyone on this server can see that you send something here, and anyone can read it: the channel's key is a public one, or it has none.";

    public const string NumberTitle = "Channel number";
    public const string NumberSummary = "You select it, and it is the same for every member. Two channels may have the same one.";
    public const string NumberShared = "The same for every member";

    /// <summary>The settings row of a channel without a number.</summary>
    public static string NoNumberSummary(bool approval) => approval ? "It gets one when Broadcast is approved" : "It gets one when you choose Broadcast";

    public const string Confirm = "Send on Broadcast";

    /// <summary>Why nothing goes or comes Direct in the channel on this connection, or null when nothing is in its way.</summary>
    public static string? DirectProblem(WebChannelStatus status) => status switch
    {
        WebChannelStatus.OverLimit => "You have more channels than the server lets this app hold at once, so nothing sent Direct goes out or arrives here. Remove a channel you do not need.",
        WebChannelStatus.Unproven => DeliveryRow.UnprovenText,
        _ => null,
    };
}
