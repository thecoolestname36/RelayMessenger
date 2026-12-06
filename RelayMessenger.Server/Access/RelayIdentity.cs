using System.Collections;
using RelayMessenger.Shared;
using RelayMessenger.Server.Broker;

namespace RelayMessenger.Server.Access;

/// <summary>
/// What the identity check proved about a web session (kept in the MQTT session items until it disconnects).
/// <see cref="Access"/> is one of <see cref="RelayAccess"/>'s values. An <c>anonymous</c> session may still carry the
/// key it claimed (and that key's node): the claim is unproven, so it is never trusted. The node is always the key's
/// (<see cref="MeshNodeNumber.FromPublicKey"/>), never sent by the client.
/// <para>
/// <see cref="Proven"/> is recorded apart from <see cref="Access"/>: a proven key that is not approved is still
/// anonymous, but it may ask the admin for access (<see cref="AccessRequests"/>), while an unproven session (it claimed
/// someone else's key) may not, or anyone could file requests in another person's name.
/// </para>
/// </summary>
public sealed record RelayIdentity(byte[] PublicKey, uint Node, string Access, bool Proven = false);

/// <summary>Text form of keys and nodes as the state file and the relay requests use them.</summary>
public static class KeyText
{
    /// <summary>The canonical base64 of a 32-byte public key.</summary>
    public static string Of(byte[] publicKey) => Convert.ToBase64String(publicKey);

    /// <summary>The canonical base64 of a key given as text; null when it is not base64 of exactly 32 bytes.</summary>
    public static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var buffer = new byte[RelayIdentityProof.KeyLength + 8];
        if (!Convert.TryFromBase64String(text.Trim(), buffer, out var written) || written != RelayIdentityProof.KeyLength) return null;
        return Convert.ToBase64String(buffer, 0, written);
    }

    /// <summary>The node of a key given as canonical base64 (<see cref="MeshNodeNumber.FromPublicKey"/>).</summary>
    public static uint NodeOf(string keyBase64) => MeshNodeNumber.FromPublicKey(Convert.FromBase64String(keyBase64));

    /// <summary>A node number as <c>!xxxxxxxx</c>.</summary>
    public static string Node(uint node) => "!" + node.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);

    public static bool TryParseNode(string? text, out uint node)
    {
        node = 0;
        return text is { Length: 9 } && text[0] == '!'
            && uint.TryParse(text.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out node);
    }
}

/// <summary>Reads the identity and trust of a session from its MQTT session items.</summary>
public static class RelayIdentities
{
    /// <summary>Key under which the <see cref="RelayIdentity"/> is kept in the session items.</summary>
    public const string SessionKey = "relay-identity";

    /// <summary>The session's identity, or null for a device session and for unknown sessions.</summary>
    public static RelayIdentity? Get(IDictionary? sessionItems)
        => sessionItems?[SessionKey] as RelayIdentity;

    /// <summary>
    /// Whether a packet from node <paramref name="from"/> delivered by this session is a trusted packet (it decides only
    /// what is removed first when storage is full): a logged-in device session (the radio login proves the radio really
    /// heard it), or a web session that proved an admin or approved identity, when <paramref name="from"/> is that
    /// identity's own node. Anything else, including every anonymous session, is untrusted.
    /// </summary>
    public static bool IsTrustedSource(IDictionary? sessionItems, uint from)
    {
        // A Device kind is only ever stored for a connection that passed the radio login (see RelayGuards).
        if (sessionItems?[ClientKinds.SessionKey] is ClientKind.Device) return true;
        var identity = Get(sessionItems);
        return identity is { Access: RelayAccess.Admin or RelayAccess.Approved } && identity.Node == from;
    }
}
