namespace RelayMessenger.Client.Services.Direct;

/// <summary>
/// How a DM goes out and what it listens to. Not "Direct", which already means "direct message" in the code
/// (<c>StoredMessage.Direct</c>, <c>DirectPeers()</c>): Broadcast is a Meshtastic packet on <c>msh/</c>, Direct is
/// web app to web app on <c>web/</c>.
/// </summary>
public enum DeliveryMode
{
    Broadcast,
    Direct,
}
