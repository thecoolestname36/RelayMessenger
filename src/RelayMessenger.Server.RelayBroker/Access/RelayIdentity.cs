using System.Collections;

namespace RelayMessenger.Server.RelayBroker.Access;

/// <summary>
/// What the identity check learned about a web session (kept in the MQTT session items until it disconnects).
/// <see cref="Proven"/> is true only when the client answered the challenge with the private key of <see cref="PublicKey"/>;
/// an unproven session may still carry the key it claimed (and that key's node), but the claim is never trusted. The node
/// is always the key's (<see cref="RelayMessenger.Shared.MeshNodeNumber.FromPublicKey"/>), never sent by the client.
/// </summary>
public sealed record RelayIdentity(byte[] PublicKey, uint Node, bool Proven = false);

/// <summary>Reads the identity of a session from its MQTT session items.</summary>
public static class RelayIdentities
{
    /// <summary>Key under which the <see cref="RelayIdentity"/> is kept in the session items.</summary>
    public const string SessionKey = "relay-identity";

    /// <summary>The session's identity, or null for a device or service session and for unknown sessions.</summary>
    public static RelayIdentity? Get(IDictionary? sessionItems)
        => sessionItems?[SessionKey] as RelayIdentity;
}
