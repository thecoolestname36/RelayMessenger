namespace RelayMessenger.Client.Services.Direct;

/// <summary>
/// What the "Delivery" section of a DM's settings page shows, decided in one place (the page only draws it): the mode in use
/// with its sentence, whether the switch is on and usable, which cloud is green, and the line for a connection whose key the
/// relay could not confirm. The sentences are the plan's, kept here so a view cannot drift from them.
/// </summary>
public sealed record DeliveryRow(DeliveryMode Mode, bool Locked, string Text, bool SwitchOn, bool SwitchDisabled, bool ShowUnproven)
{
    public const string DirectText = "Direct: web app to web app. Radios are left out.";
    public const string BroadcastText = "Broadcast: everyone on this server, radios included.";

    /// <summary>Provisional wording: one place so it can change.</summary>
    public const string UnprovenText = "Direct does not work on this connection: the relay could not confirm this app's key.";

    public static string LockedText(string name) => $"Broadcast: {name} has not been seen on the web app.";

    /// <summary>The cloud in use is green (<c>--accent</c>), the other grey (<c>--text-2</c>): the page shows which icon the next message gets.</summary>
    public bool IsGreen(DeliveryMode cloud) => cloud == Mode;

    public static DeliveryRow For(DeliveryModeService delivery, WebDmStatus connection, uint peer, string name)
        => From(delivery.ModeOf(peer), delivery.IsLocked(peer), connection, name);

    public static DeliveryRow From(DeliveryMode mode, bool locked, WebDmStatus connection, string name) => new(
        mode,
        locked,
        mode == DeliveryMode.Direct ? DirectText : locked ? LockedText(name) : BroadcastText,
        SwitchOn: mode == DeliveryMode.Direct,
        SwitchDisabled: locked,
        ShowUnproven: connection == WebDmStatus.Unproven);
}
