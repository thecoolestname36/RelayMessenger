namespace RelayMessenger.Server.Relay.Broker;

/// <summary>
/// Topic access control for the relay: the Meshtastic <c>msh/</c> namespace only, for publishing and subscribing alike.
/// A web client talks to the relay as a radio does; everything else (the old <c>relay/</c> request topics included) is refused.
/// </summary>
public sealed class TopicAcl
{
    private const string AllowedPrefix = "msh/";

    public static bool IsAllowedTopic(string? topic) =>
        !string.IsNullOrWhiteSpace(topic) && topic.StartsWith(AllowedPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a topic a client may publish to: <c>msh/…</c> only (service accounts may not publish at all, see <see cref="RelayGuards"/>).</summary>
    public static bool IsAllowedPublish(string? topic) => IsAllowedTopic(topic);
}
