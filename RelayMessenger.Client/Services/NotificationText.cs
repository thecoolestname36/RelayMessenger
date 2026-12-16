using RelayMessenger.Client.Services.Notifications;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>What a chat's notification row offers when its action is tapped.</summary>
public enum NotificationRowAction { None, Enable, AskAdmin, RequestPermission }

/// <summary>
/// What <c>Shared/NotificationRow</c> shows for one chat: the bell, the status line, the switch (my own, once enabled), the one
/// action button and the calm notices. <paramref name="Notice"/> is the encryption notice, <paramref name="Reason"/> the
/// trusted-only or keyless reason.
/// </summary>
public sealed record NotificationRowView(
    bool Visible, string Icon, string Color, string StateName, string Status,
    bool ShowSwitch, bool SwitchOn, bool SwitchEnabled,
    NotificationRowAction Action, string? ActionLabel,
    string? Notice, string? Reason, bool CanStopForEveryone);

/// <summary>Wording and decisions of the notification UI (docs/relay-services-plan.md §0, §3). Pure, so it is unit-tested.</summary>
public static class NotificationText
{
    public const string KeyNotice = "Notifications store this channel's key on the server, so the channel is no longer end-to-end encrypted.";
    public const string TrustedOnlyReason = "This channel uses a public key that anyone knows, so only approved users can get its notifications.";
    public const string KeylessReason = "This channel has no encryption, so the server does not keep its history or send its notifications.";
    public const string Offline = "Relay Services offline";
    public const string WaitingForNodeInfo = "Waiting for their node info";
    public const string DeviceTitle = "Notifications on this device";
    public const string DeviceSummary = "Off stops every notification here and removes this device's registration.";
    public const string EnablesHistoryNote = "Enabling notifications also keeps this channel's history on the server.";

    /// <summary>The conversation id (text form) of a channel as Relay Services know it.</summary>
    public static string ChannelId(ChannelConfig channel)
        => KeyedConversationId.ForChannel(channel.Name.Trim(), Mesh.MeshCrypto.ExpandPsk(channel.Psk ?? "")).ToString();

    /// <summary>The conversation id of the direct messages between two nodes.</summary>
    public static string DirectId(uint me, uint peer) => KeyedConversationId.Direct(me, peer).ToString();

    /// <summary>A channel with no encryption (§0): no history, no notifications.</summary>
    public static bool IsKeyless(ChannelConfig channel)
    {
        try { return KeyedConversationId.ForChannel(channel.Name.Trim(), Mesh.MeshCrypto.ExpandPsk(channel.Psk ?? "")).IsKeyless; }
        catch (Exception ex) when (ex is ArgumentException or FormatException) { return false; }
    }

    /// <summary>The message for a refused call (<c>name-taken</c> says to rename); null on success.</summary>
    public static string? Error(ServicesResult result, string? name = null)
    {
        if (result.Ok) return null;
        if (result.Unreachable) return Offline;
        return result.Code switch
        {
            ServicesErrors.NameTaken => NameTaken(name ?? "this channel"),
            ServicesErrors.Keyless => KeylessReason,
            ServicesErrors.Forbidden => "Not allowed.",
            ServicesErrors.NodeBound => NodeCollides,
            ServicesErrors.Busy => "The server is busy. Try again.",
            _ => "That did not work. Try again.",
        };
    }

    /// <summary>In place of the row while a channel's name or key is being edited (it is another chat once saved).</summary>
    public const string SaveFirst = "Save the channel to change notification settings";

    /// <summary>An access request whose node number is a trusted user's, with another key: node numbers are 32 bits, so one can be made to match.</summary>
    public const string NodeCollides = "This node number belongs to a user who is already approved, with another key. It may be someone posing as them, so it cannot be approved.";

    public static string NameTaken(string name)
        => $"A channel named {name} is already keeping history on this server. Rename your channel (everyone in it, radios included, needs the new name) to keep its history.";

    /// <summary>The row for <paramref name="state"/>; <paramref name="direct"/> for a DM (its History switch enables both members).</summary>
    public static NotificationRowView Row(ChatNotificationState state, bool direct)
    {
        string? notice = state.ShowsKeyNotice && !direct ? KeyNotice : null;
        string? reason = state.TrustedOnly ? TrustedOnlyReason : null;
        NotificationRowView V(string icon, string color, string name, string status, bool sw = false, bool on = false, bool enabled = true,
            NotificationRowAction action = NotificationRowAction.None, string? label = null, bool stop = false)
            => new(true, icon, color, name, status, sw, on, enabled, action, label, notice, reason, stop);

        switch (state.Availability)
        {
            case ChatNotificationAvailability.Hidden:
                return new(false, "bi-bell-slash", "grey", "hidden", "", false, false, false, NotificationRowAction.None, null, null, null, false);
            case ChatNotificationAvailability.Offline:
                return V("bi-bell-slash", "grey", "offline", Offline);
            case ChatNotificationAvailability.Unencrypted:
                return new(true, "bi-bell-slash", "grey", "keyless", "Off", true, false, false, NotificationRowAction.None, null, null, KeylessReason, false);
            case ChatNotificationAvailability.Blocked:
                return V("bi-bell-slash", "grey", "blocked", "Blocked in browser settings.");
            case ChatNotificationAvailability.NeedsTrust:
                return state.Request switch
                {
                    AccessRequestStates.Pending => V("bi-bell", "yellow", "pending", "Waiting for approval."),
                    AccessRequestStates.Denied => V("bi-bell-slash", "red", "denied", "Not approved by the admin.",
                        action: NotificationRowAction.AskAdmin, label: "Ask again"),
                    _ => V("bi-bell-slash", "grey", "ask", "Off",
                        action: NotificationRowAction.AskAdmin, label: "Ask the admin"),
                };
            case ChatNotificationAvailability.CanEnable:
                return V("bi-bell-slash", "grey", "off", "Off",
                    action: NotificationRowAction.Enable, label: direct ? "Keep history and notify" : "Enable for this channel");
            default: // Enabled
                // A channel is stopped for everyone by an approved user (a DM by its History switch); others only have their own switch.
                var stop = !direct && state.CanStopForEveryone;
                if (!state.Mine) return V("bi-bell-slash", "grey", "muted", "Off for me", sw: true, on: false, stop: stop);
                return V("bi-bell-fill", "green", "on", "On", sw: true, on: true, stop: stop);
        }
    }

    /// <summary>Main-button label, title and body of the popup.</summary>
    public static (string Title, string Body, string Allow) Ask(NotificationAsk ask) => (
        $"Notify about {ask.Title}?",
        ask.Action == NotificationAskAction.AskAdmin
            ? "Only approved users can turn on notifications for this chat. The admin will be asked."
            : "Get a notification when a new message arrives.",
        ask.Action == NotificationAskAction.AskAdmin ? "Ask the admin" : "Allow");
}
