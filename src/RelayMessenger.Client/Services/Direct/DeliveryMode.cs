namespace RelayMessenger.Client.Services.Direct;

/// <summary>
/// How what the user sends goes out, in a DM and in a channel: Broadcast is a Meshtastic packet on <c>msh/</c>, which radios transmit,
/// Direct is sealed, web app to web app, on <c>web/</c>. It is about sending only: what arrives says nothing about it.
/// </summary>
public enum DeliveryMode
{
    Broadcast,
    Direct,
}
