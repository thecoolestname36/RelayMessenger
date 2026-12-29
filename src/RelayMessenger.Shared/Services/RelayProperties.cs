namespace RelayMessenger.Shared.Services;

/// <summary>
/// MQTT 5 user properties the relay (<c>RelayMessenger.Server.RelayBroker</c>) sets (docs/relay-services-plan.md §1). The relay
/// removes every property a client sent (but the app headers, <see cref="AppHeaders"/>) before stamping its own, so a subscriber
/// can trust them. MQTT 3.1.1 clients (most radios) never see user properties; payloads are untouched.
/// </summary>
public static class RelayProperties
{
    /// <summary>On every <c>msh/…/2/e/…</c> publish: who sent it, one of <see cref="SourceRadio"/>, <see cref="SourceWebProven"/>, <see cref="SourceWeb"/>.</summary>
    public const string Source = "relay-src";

    /// <summary>From a device (radio login or radio port). Proves nothing about the packet's <c>from</c> (RF is unauthenticated).</summary>
    public const string SourceRadio = "radio";

    /// <summary>From a web session that proved its key, whose node equals the envelope's <c>from</c>; <see cref="Key"/> is set.</summary>
    public const string SourceWebProven = "web-proven";

    /// <summary>From any other web session.</summary>
    public const string SourceWeb = "web";

    /// <summary>With <see cref="SourceWebProven"/>: the proven X25519 public key, base64. Public keys are public.</summary>
    public const string Key = "relay-key";

    /// <summary>On every <c>msh/…/2/e/…</c> publish: the relay's time, Unix ms, strictly increasing (<c>RelayClock</c>).</summary>
    public const string Time = "relay-time-ms";

    /// <summary>CONNACK: the relay's clock, Unix ms (<c>RelayClock</c>).</summary>
    public const string ServerTime = "server-time-ms";
}
