using RelayMessenger.Shared;

namespace RelayMessenger.Server.Broker;

/// <summary>
/// Topic access control for the relay. Subscriptions: only the Meshtastic <c>msh/</c> namespace (nobody may subscribe to
/// <c>relay/</c>; answers are put into the asking session directly). Publishes: <c>msh/</c>, plus the one relay request
/// topic, which the history wiring handles and never forwards (and refuses from radios).
/// </summary>
public sealed class TopicAcl
{
    private const string AllowedPrefix = "msh/";

    public static bool IsAllowedTopic(string? topic) =>
        !string.IsNullOrWhiteSpace(topic) && topic.StartsWith(AllowedPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a topic a client may publish to: <c>msh/…</c> or exactly <see cref="RelayProtocol.RequestTopic"/>.</summary>
    public static bool IsAllowedPublish(string? topic) => IsAllowedTopic(topic) || topic == RelayProtocol.RequestTopic;
}
