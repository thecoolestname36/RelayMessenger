namespace RelayMessenger.Client.Services;

/// <summary>
/// A message on a subscribed topic, as <see cref="IMqttService.RawMessageReceived"/> hands it on, or a stored one from a history page.
/// </summary>
/// <param name="Topic">Its <c>msh/</c> or <c>web/</c> topic.</param>
/// <param name="Payload">The raw <c>ServiceEnvelope</c> bytes, or the sealed Direct message.</param>
/// <param name="RelayTime">The relay's time for it (<c>relay-time-ms</c>); null if absent.</param>
/// <param name="Replayed">
/// Stored history, not live. Receivers must never act on replayed packets as if they were new (no answers, never forwarded to
/// a radio).
/// </param>
/// <param name="ProvenKey">
/// The public key of the web session that sent it, when the relay checked that key (<c>relay-src</c> is <c>web-proven</c>) and so
/// that the packet's sender is its node; null for a radio's packet and an unproven session's.
/// </param>
public sealed record MeshDelivery(string Topic, byte[] Payload, DateTime? RelayTime, bool Replayed, byte[]? ProvenKey = null);
