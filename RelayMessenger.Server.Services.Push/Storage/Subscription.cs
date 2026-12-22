using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.Push.Storage;

/// <summary>
/// One registered browser endpoint of a proven identity key (base64). <paramref name="Channels"/> are the conversation ids
/// (<c>ch:{hash}:{keyId}:{name}</c>) whose member certificate the caller showed; <paramref name="MutedDirects"/> are peer
/// public keys (64 lower-case hex). Only public keys and ids are stored.
/// </summary>
public sealed record Subscription(string Key, string Endpoint, string P256dh, string Auth, string[] Channels,
    bool AllDirects, string[] MutedDirects, DateTimeOffset Added)
{
    /// <summary>The node number of the proven key.</summary>
    public uint Node() => MeshNodeNumber.FromPublicKey(Convert.FromBase64String(Key));
}
