namespace RelayMessenger.Client.Options;

/// <summary>
/// Broker connection settings (appsettings section <see cref="SectionName"/>). Web clients use MQTT over
/// WebSocket (<see cref="BrokerUrl"/>). Radios use the same WebSocket when the Meshtastic phone app forwards them
/// ("MQTT Client Proxy", logging in with the device credentials), or the broker's TCP listener
/// (<see cref="DeviceServer"/>) when they have their own Wi-Fi or Ethernet.
/// </summary>
public sealed class MqttOptions
{
    public const string SectionName = "MqttSettings";

    /// <summary>The relay's MQTT-over-WebSocket address. No default in code: set it in appsettings (<c>wwwroot/appsettings.Production.json</c> for a deployment).</summary>
    public string BrokerUrl { get; set; } = "";

    /// <summary>Meshtastic root-topic region (the client subscribes to <c>msh/{Region}/2/e/#</c>).</summary>
    public string Region { get; set; } = "US";

    /// <summary>
    /// Where radios with their own Wi-Fi/Ethernet connect (host:port; plain TCP unless <see cref="DeviceTls"/>), shown in Connection → "Set up a radio".
    /// Empty (the default) hides that option: the relay's TCP port has no public address, so radios use the phone app.
    /// </summary>
    public string DeviceServer { get; set; } = "";

    /// <summary>
    /// True when the operator put TLS on the relay's radio endpoint (an https <c>Radio</c> URL with a certificate), so
    /// Connection → "Set up a radio" tells radio owners to turn TLS on. It does not change how the app connects.
    /// </summary>
    public bool DeviceTls { get; set; }
}
