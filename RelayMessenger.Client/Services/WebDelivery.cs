namespace RelayMessenger.Client.Services;

/// <summary>
/// A message on a <c>web/</c> topic, as <see cref="IMqttService.WebMessageReceived"/> hands it on: Direct messages have a lane
/// of their own and never come through <see cref="IMqttService.RawMessageReceived"/>.
/// </summary>
/// <param name="Topic">Its <c>web/1/{kind}/{to}/{from}</c> topic.</param>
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
