using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.Push.Storage;

/// <summary>One registered browser endpoint of a proven identity key (base64).</summary>
public sealed record Subscription(string Key, string Endpoint, string P256dh, string Auth, StoredChannel[] Channels,
    bool AllDirects, uint[] MutedDirects, DateTimeOffset Added)
{
    /// <summary>The node number of the proven key.</summary>
    public uint Node() => MeshNodeNumber.FromPublicKey(Convert.FromBase64String(Key));
}
