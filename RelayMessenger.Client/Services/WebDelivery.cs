namespace RelayMessenger.Client.Services;

/// <summary>
/// What came on a <c>web/</c> topic, as <see cref="IMqttService.WebMessageReceived"/> hands it on: what is Direct has a lane
/// of its own and never comes through <see cref="IMqttService.RawMessageReceived"/>.
/// </summary>
/// <param name="Topic">Its <c>web/1/{scope}/{kind}/{address}/{from}</c> topic.</param>
/// <param name="Payload">The sealed message bytes.</param>
/// <param name="RelayTime">The relay's stored time for it (<c>relay-time-ms</c>); null if absent.</param>
public sealed record WebDelivery(string Topic, byte[] Payload, DateTime? RelayTime);

/// <summary>Whether this connection can carry <c>web/</c> messages (the relay's CONNACK <c>web-dm</c>, and the filters being in).</summary>
public enum WebDmStatus
{
    /// <summary>No announced connection.</summary>
    NotConnected,
    /// <summary><c>web-dm</c> = 1 and both filters are acknowledged: <c>web/</c> messages go and come.</summary>
    Ready,
    /// <summary>Connected, but the relay could not confirm our key: <c>msh/</c> works, <c>web/</c> does not.</summary>
    Unproven,
}

/// <summary>Whether this connection holds a Direct channel: the relay hands over what is sent there, and takes ours, only then.</summary>
public enum WebChannelStatus
{
    /// <summary>Not in yet: no connection, or its SUBACK is still to come.</summary>
    Waiting,
    /// <summary>Its subscription is acknowledged: it can be written to.</summary>
    Ready,
    /// <summary>One more than the relay lets an app hold at once (its CONNACK <c>web-channels</c>): never asked for.</summary>
    OverLimit,
    /// <summary>Connected, but the relay could not confirm our key: there are no Direct channels.</summary>
    Unproven,
}
