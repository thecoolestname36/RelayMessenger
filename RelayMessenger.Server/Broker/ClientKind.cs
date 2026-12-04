using System.Collections;
using System.Net;
using MQTTnet.Adapter;

namespace RelayMessenger.Server.Broker;

/// <summary>Which kind of client a connection is. It decides the publish rate limit and whether relay auth applies.</summary>
public enum ClientKind
{
    /// <summary>Everything that is not a device: the browser clients on the <c>/msh</c> WebSocket endpoint.</summary>
    Web = 0,

    /// <summary>
    /// A Meshtastic node: on the raw TCP MQTT listener, or forwarded over the <c>/msh</c> WebSocket by the Meshtastic
    /// phone app ("MQTT Client Proxy"), which logs in with the device username. Devices never receive replayed history.
    /// </summary>
    Device = 1,
}

public static class ClientKinds
{
    /// <summary>Key under which the kind is kept in the MQTT session items (also visible to the publish interceptor).</summary>
    public const string SessionKey = "relay-client-kind";

    /// <summary>
    /// True when the connection arrived on the radio TCP port (Over Kestrel the WebSocket endpoint reports the HTTP port). Tests give the in-process broker's single listener as
    /// <paramref name="devicePort"/> to make it the radio port, or -1 to make it stand in for the WebSocket endpoint.
    /// </summary>
    public static bool IsDevicePort(IMqttChannelAdapter adapter, int devicePort)
        => adapter.LocalEndPoint is IPEndPoint { Port: var p } && p == devicePort;

    /// <summary>
    /// The kind stored for the session. <see cref="ClientKind.Device"/> is stored only for a connection that passed the
    /// radio login, so it also means "logged-in device" (see <see cref="RelayIdentities.IsTrustedSource"/>).
    /// </summary>
    public static ClientKind Get(IDictionary? sessionItems)
        => sessionItems?[SessionKey] is ClientKind kind ? kind : ClientKind.Web; // unknown: the stricter kind
}
