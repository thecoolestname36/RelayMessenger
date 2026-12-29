namespace RelayMessenger.Client.Services.Direct;

/// <summary>
/// What "How you send" on a message's settings page shows, decided in one place (the page only draws it): the mode in use
/// with its sentence, whether Direct can be chosen, and the line for a connection whose key the relay could not confirm.
/// </summary>
public sealed record DeliveryRow(DeliveryMode Mode, string Text, bool DirectDisabled, bool ShowUnproven)
{
    /// <summary>Provisional wording: one place so it can change.</summary>
    public const string UnprovenText = "Direct does not work on this connection: the relay could not confirm this app's key.";

    public const string OnlyOnRadioText = "Only seen on a radio. Direct needs the web app.";
    public const string BroadcastForRadio = "Broadcast is for reaching a radio.";

    public static string DirectText(string name) => $"To {name}'s web app";

    public static string BroadcastText(string name) => $"To {name} over the mesh";

    public static DeliveryRow For(DeliveryModeService delivery, WebDmStatus connection, uint peer, string name)
        => From(delivery.ModeOf(peer), !delivery.IsSeenOnWeb(peer), connection, name);

    /// <param name="unseen">Never seen on the web app: Broadcast is the only way there is.</param>
    public static DeliveryRow From(DeliveryMode mode, bool unseen, WebDmStatus connection, string name) => new(
        mode,
        unseen && mode == DeliveryMode.Broadcast ? OnlyOnRadioText : mode == DeliveryMode.Direct ? DirectText(name) : BroadcastText(name),
        DirectDisabled: unseen && mode == DeliveryMode.Broadcast,
        ShowUnproven: connection == WebDmStatus.Unproven);
}
