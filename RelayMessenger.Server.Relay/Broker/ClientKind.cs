using System.Collections;
using System.Net;
using MQTTnet.Adapter;

namespace RelayMessenger.Server.Relay.Broker;

/// <summary>Which kind of client a connection is. It decides the publish rate limit, whether publishing is allowed and which login applies.</summary>
public enum ClientKind
{
    /// <summary>Everything that is not a device or a service: the browser clients on the <c>/msh</c> WebSocket endpoint.</summary>
    Web = 0,

    /// <summary>
    /// A Meshtastic node: on the raw TCP MQTT listener, or forwarded over the <c>/msh</c> WebSocket by the Meshtastic
    /// phone app ("MQTT Client Proxy"), which logs in with the device username.
    /// </summary>
    Device = 1,

    /// <summary>
    /// A read-only service account (<c>RelayAuth:Services</c>), e.g. a module of the Services host. It subscribes to
    /// <c>msh/</c> and the <c>web/</c> service filters and never publishes: a publishing account would reach radios.
    /// </summary>
    Service = 2,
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

    /// <summary>Key under which the login name of the connection that made the session is kept ("" for a web session).</summary>
    public const string LoginKey = "relay-login";

    /// <summary>The login name the session was made with; "" for a web session and for unknown sessions.</summary>
    public static string LoginOf(IDictionary? sessionItems) => sessionItems?[LoginKey] as string ?? "";

    /// <summary>
    /// The kind stored for the session. <see cref="ClientKind.Device"/> and <see cref="ClientKind.Service"/> are stored
    /// only for a connection that passed its login.
    /// </summary>
    public static ClientKind Get(IDictionary? sessionItems)
        => sessionItems?[SessionKey] is ClientKind kind ? kind : ClientKind.Web; // unknown: the stricter kind
}
