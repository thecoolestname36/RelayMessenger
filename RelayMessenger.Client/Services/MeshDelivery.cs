namespace RelayMessenger.Client.Services;

/// <summary>
/// A mesh message on a subscribed topic, as <see cref="IMqttService.RawMessageReceived"/> hands it on.
/// </summary>
/// <param name="Topic">Its <c>msh/</c> topic.</param>
/// <param name="Payload">The raw <c>ServiceEnvelope</c> bytes.</param>
/// <param name="RelayTime">The relay's stored time for it (<c>relay-time-ms</c>); null if absent.</param>
/// <param name="Replayed">
/// Replayed history (the relay's <c>relay-replay</c> flag), not live. Receivers must never act on replayed packets as if
/// they were new (no answers, never forwarded to a radio).
/// </param>
/// <param name="Hole">For a streamed history packet, its <c>relay-hole</c> tag (<c>{stream}:{hole}</c>); null otherwise.</param>
/// <param name="Handled">
/// Called by the router once it has handled the message (including duplicates and drops). For streamed history this sends
/// the PUBACK that lets the relay send the next packet (docs/history-sync-plan.md §6). Null for live messages.
/// </param>
public sealed record MeshDelivery(string Topic, byte[] Payload, DateTime? RelayTime, bool Replayed, string? Hole = null,
    Func<ValueTask>? Handled = null)
{
    /// <summary>Reports the message handled (see <see cref="Handled"/>); a no-op when there is nothing to acknowledge.</summary>
    public ValueTask MarkHandledAsync() => Handled?.Invoke() ?? ValueTask.CompletedTask;
}
