using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>What the Notifications row says (docs/push-notifications-poc-plan.md "Client UI").</summary>
public enum NotificationState
{
    Off,
    /// <summary>Off, and the stored key was rejected.</summary>
    OffKeyRejected,
    NoKey,
    Checking,
    Unreachable,
    /// <summary>The key is accepted and the system permission is not granted yet: the text is a button that asks.</summary>
    NeedsPermission,
    On,
    KeyRejected,
    Blocked,
    NotSupported,
}

/// <summary>Status, icon and texts of the Notifications row. Pure, so it is unit-tested.</summary>
public static class NotificationText
{
    public const string InvalidKeyText = "Not saved: a key is 16 to 64 letters, digits, \"-\" or \"_\".";

    private const string Dots = "••••••••";

    /// <summary>The switch can be used: Android with push, and the permission is not blocked. A rejected key or an unreachable service never disables it.</summary>
    public static bool CanSwitch(bool supported, string permission) => supported && permission != "denied";

    /// <summary>The row's state. <paramref name="registered"/> counts only once the key is accepted and the permission granted.</summary>
    public static NotificationState State(bool supported, string permission, bool on, bool hasKey, KeyCheck check, bool registered)
    {
        if (!supported) return NotificationState.NotSupported;
        if (permission == "denied") return NotificationState.Blocked;
        if (!on) return hasKey && check == KeyCheck.Rejected ? NotificationState.OffKeyRejected : NotificationState.Off;
        if (!hasKey) return NotificationState.NoKey;
        return check switch
        {
            KeyCheck.Rejected => NotificationState.KeyRejected,
            KeyCheck.Unreachable => NotificationState.Unreachable,
            KeyCheck.Accepted when permission != "granted" => NotificationState.NeedsPermission,
            KeyCheck.Accepted when registered => NotificationState.On,
            _ => NotificationState.Checking, // not asked yet, being asked, or accepted and still registering
        };
    }

    /// <summary>In place of "Allow notifications." while the page is unsaved: its save button (<paramref name="save"/>) asks.</summary>
    public static string AsksOnSave(string save) => $"Allow notifications when you tap {save}.";

    public static string Text(NotificationState state) => state switch
    {
        NotificationState.Off => "Off",
        NotificationState.NoKey => "Paste a key from an invite.",
        NotificationState.Checking => "Checking…",
        NotificationState.Unreachable => "Can't reach the notification service.",
        NotificationState.NeedsPermission => "Allow notifications.",
        NotificationState.On => "On",
        NotificationState.KeyRejected or NotificationState.OffKeyRejected => "Key not accepted. Ask for a new invite.",
        NotificationState.Blocked => "Blocked in browser settings.",
        NotificationState.NotSupported => "Not supported on this device.",
        _ => "",
    };

    /// <summary>The bell: filled when on, outlined while something is still needed, crossed out when nothing will arrive.</summary>
    public static string Icon(NotificationState state) => state switch
    {
        NotificationState.On => "bi-bell-fill",
        NotificationState.NoKey or NotificationState.Checking or NotificationState.Unreachable or NotificationState.NeedsPermission => "bi-bell",
        _ => "bi-bell-slash",
    };

    /// <summary>The bell's colour, also the text's: <c>grey</c>, <c>yellow</c>, <c>green</c> or <c>red</c>.</summary>
    public static string Color(NotificationState state) => state switch
    {
        NotificationState.NoKey or NotificationState.Checking or NotificationState.Unreachable or NotificationState.NeedsPermission => "yellow",
        NotificationState.On => "green",
        NotificationState.KeyRejected or NotificationState.OffKeyRejected => "red",
        _ => "grey",
    };

    /// <summary>The icon's <c>data-state</c>.</summary>
    public static string StateName(NotificationState state) => state switch
    {
        NotificationState.Off => "off",
        NotificationState.OffKeyRejected => "off-rejected",
        NotificationState.NoKey => "no-key",
        NotificationState.Checking => "checking",
        NotificationState.Unreachable => "unreachable",
        NotificationState.NeedsPermission => "allow",
        NotificationState.On => "on",
        NotificationState.KeyRejected => "rejected",
        NotificationState.Blocked => "blocked",
        _ => "unsupported",
    };

    /// <summary>A committed key as the field shows it when it is not focused: dots and the last 4 characters.</summary>
    public static string Mask(string? key)
        => string.IsNullOrEmpty(key) ? "" : key.Length <= 4 ? Dots : Dots + key[^4..];

    /// <summary>Why a typed (trimmed) key cannot be saved, or null. Empty is fine: it clears the key.</summary>
    public static string? KeyError(string key) => key.Length == 0 || PushProof.IsValidKey(key) ? null : InvalidKeyText;
}
