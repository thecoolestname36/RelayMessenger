namespace RelayMessenger.Shared.Services;

/// <summary>
/// MQTT 5 user properties the new relay (<c>RelayMessenger.Server.Relay</c>) sets (docs/relay-services-plan.md §1). The
/// relay strips every client-sent <c>relay-*</c> property from a publish before stamping its own, so a subscriber can trust
/// them. MQTT 3.1.1 clients (most radios) never see user properties; payloads are untouched.
/// </summary>
public static class RelayProperties
{
    /// <summary>Prefix of every property the relay owns; stripped from client publishes.</summary>
    public const string Prefix = "relay-";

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

    /// <summary>True for a property name the relay owns (<see cref="Prefix"/>).</summary>
    public static bool IsRelayOwned(string? name) => name is not null && name.StartsWith(Prefix, StringComparison.Ordinal);
}
