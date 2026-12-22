using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>The Relay Services status card on the Connection tab: its colour class, icon, state word and the line under it.</summary>
public sealed record ServicesStatusView(string Class, string Icon, string Text, string Detail);

/// <summary>
/// The wording of Connection → Relay Services (the status card and the Access, History and Notifications group headers),
/// kept out of the Razor file so it is unit-tested.
/// </summary>
public static class ServicesStatusText
{
    public const string NotSetUpDetail = "This relay has no Relay Services. Chat, map and direct messages work without it.";
    public const string OfflineDetail = "Trying again · chat, map and direct messages still work";

    public static ServicesStatusView Status(ServicesState state, string address, string access) => state switch
    {
        ServicesState.Connected => new("conn-ok", "bi-cloud-check", "Connected", $"{address} · {HistoryNotice.AccessText(access)} access"),
        ServicesState.Connecting => new("conn-wait", "bi-cloud-arrow-up", "Connecting", $"Reaching {address}…"),
        ServicesState.Offline => new("conn-bad", "bi-cloud-slash", "Offline", OfflineDetail),
        _ => new("conn-off", "bi-cloud", "Not set up", NotSetUpDetail),
    };

    /// <summary>The Access group's header: the level, the requests waiting (admins), or that it is from the last connection.</summary>
    public static string AccessSummary(ServicesState state, string access, int pendingRequests)
    {
        var level = HistoryNotice.AccessText(access);
        if (state != ServicesState.Connected) return $"{level} (when last connected)";
        if (access == ServicesAccess.Admin && pendingRequests > 0)
            return $"{level} · {pendingRequests} {(pendingRequests == 1 ? "request" : "requests")} waiting";
        return level;
    }

    /// <summary>The "Server access" row: the level first (one word), then what it allows.</summary>
    public static string AccessDetail(string access) => access switch
    {
        ServicesAccess.Admin => "Admin: you approve users, keep channels for everyone and manage the stored history.",
        ServicesAccess.Approved => "Approved: you keep your own conversations and turn on their notifications without asking.",
        _ => "Anonymous: keeping a conversation or turning on its notifications asks the admin once; after an approval you no longer ask.",
    };

    /// <summary>The History group's header: Services' state while it is not answering, else the sync's.</summary>
    public static string HistorySummary(ServicesState state, HistorySyncRow? sync) => state switch
    {
        ServicesState.Offline => NotificationText.Offline,
        ServicesState.Connecting => "Waiting for Relay Services",
        _ => sync?.Text ?? "Syncs once the relay is connected",
    };

    /// <summary>The History group's icon: the sync's (spinning while it loads), or a cloud while Services is not answering.</summary>
    public static string HistoryIcon(ServicesState state, HistorySyncRow? sync)
        => state != ServicesState.Connected ? "bi-cloud-slash"
            : sync is null ? "bi-bookmark"
            : sync.Icon + (sync.State == HistorySyncState.Loading ? " app-spin" : "");

    /// <summary>The Notifications group's header: what this device does.</summary>
    public static string NotificationsSummary(ServicesState state, bool offered, bool available, string permission, bool deviceEnabled, bool problem)
        => !offered ? "Not offered by the server"
            : !available ? "Not available in this browser"
            : permission == "denied" ? "Blocked in browser settings"
            : state == ServicesState.Offline ? NotificationText.Offline
            : !deviceEnabled ? "Off on this device"
            : problem ? "Not registered" : "On for this device";

    public static string NotificationsIcon(bool supported, bool deviceEnabled) => supported && deviceEnabled ? "bi-bell-fill" : "bi-bell-slash";
}
