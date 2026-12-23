using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Notifications;

namespace RelayMessenger.Client.Services;

/// <summary>What a chat's notification row offers when its action is tapped.</summary>
public enum NotificationRowAction { None, AskAdmin }

/// <summary>
/// What <c>Shared/NotificationRow</c> shows for one chat: the bell, the status line, the switch (my own, once approved) and the one
/// action button.
/// </summary>
public sealed record NotificationRowView(
    bool Visible, string Icon, string Color, string StateName, string Status,
    bool ShowSwitch, bool SwitchOn, bool SwitchEnabled,
    NotificationRowAction Action, string? ActionLabel);

/// <summary>Wording and decisions of the notification UI (docs/conversation-modes-plan.md §8). Pure, so it is unit-tested.</summary>
public static class NotificationText
{
    public const string Offline = "Relay Services offline";
    /// <summary>Approved and switched on, but the browser was never asked: nothing arrives on this device yet.</summary>
    public const string NotAllowedYet = "Not allowed in this browser yet";
    public const string WaitingForNodeInfo = "Waiting for their node info";

    /// <summary>In a DM's History and Notifications sections while the other person's public key is not known: such a DM has no id.</summary>
    public const string WaitingForPublicKey = "Waiting for this node's NODEINFO (public key).";
    /// <summary>Connection → Relay Services → Notifications: only a web app's message tells the server to alert (no server holds a key to read the rest).</summary>
    public const string RadioNoteTitle = "Messages from radios";
    public const string RadioNote = "A message sent from a radio does not notify. You see it when you open the app.";
    public const string WhichChats = "Turn a chat's notifications on in its settings, once the admin has approved them for it.";
    public const string NotOffered = "The server does not send notifications.";
    public const string NotSupported = "This browser cannot receive notifications from Relay Services.";
    public const string NotRegistered = "The server could not register this device. It is tried again.";
    public const string NoBrowserSubscription = "The browser did not allow a push subscription, so nothing arrives here while the app is closed.";
    public const string DeviceTitle = "Notifications on this device";
    public const string DeviceSummary = "Off stops every notification here and removes this device's registration.";

    /// <summary>The row for <paramref name="state"/>: a channel and a DM alike. <paramref name="admin"/>: an admin's own request is approved at once.</summary>
    public static NotificationRowView Row(ChatNotificationState state, bool admin = false)
    {
        NotificationRowView V(string icon, string color, string name, string status, bool sw = false, bool on = false,
            NotificationRowAction action = NotificationRowAction.None, string? label = null)
            => new(true, icon, color, name, status, sw, on, true, action, label);

        switch (state.Availability)
        {
            case ChatNotificationAvailability.Hidden:
                return new(false, "bi-bell-slash", "grey", "hidden", "", false, false, false, NotificationRowAction.None, null);
            case ChatNotificationAvailability.Offline:
                return V("bi-bell-slash", "grey", "offline", Offline);
            case ChatNotificationAvailability.Blocked:
                return V("bi-bell-slash", "grey", "blocked", "Blocked in browser settings.");
            case ChatNotificationAvailability.NeedsApproval:
                return state.Approval switch
                {
                    ApprovalState.Pending => V("bi-bell", "yellow", "pending", "Waiting for approval."),
                    ApprovalState.Denied => V("bi-bell-slash", "red", "denied", $"{ApprovalText.Refused}.",
                        action: NotificationRowAction.AskAdmin, label: ApprovalText.Button(admin, refused: true)),
                    _ => V("bi-bell-slash", "grey", "ask", "Off",
                        action: NotificationRowAction.AskAdmin, label: ApprovalText.Button(admin, refused: false)),
                };
            default: // Enabled: my own switch
                if (!state.Mine) return V("bi-bell-slash", "grey", "muted", "Off for me", sw: true, on: false);
                if (state.NeedsPermission) return V("bi-bell", "yellow", "allow", NotAllowedYet, sw: true, on: true);
                return V("bi-bell-fill", "green", "on", "On", sw: true, on: true);
        }
    }

    /// <summary>Main-button label, title and body of the popup. <paramref name="admin"/>: an admin approves where a user asks.</summary>
    public static (string Title, string Body, string Allow) Ask(NotificationAsk ask, bool admin = false) => (
        $"Notify about {ask.Title}?",
        ask.Action != NotificationAskAction.AskAdmin ? "Get a notification when a new message arrives."
            : admin ? "Notifications are not approved for this chat yet. As an admin you approve them for everyone in it."
            : "An admin has to approve notifications for this chat first. The admin will be asked.",
        ask.Action == NotificationAskAction.AskAdmin ? ApprovalText.Button(admin, refused: false) : "Allow");
}
