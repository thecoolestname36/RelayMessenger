using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Real conversation ids for tests (docs/no-server-keys-plan.md §2.1): identities made from a seed byte, a DM by the two public keys, a channel by its signing key.</summary>
internal static class TestIds
{
    /// <summary>A node identity whose private key is 32 times <paramref name="seed"/>; the same seed is always the same identity.</summary>
    public static MeshIdentity Identity(byte seed) => MeshIdentity.FromPrivateKey(Enumerable.Repeat(seed, 32).ToArray(), $"Node {seed}", $"N{seed}");

    /// <summary>The id (text) of the DM of two identities.</summary>
    public static string Dm(byte a, byte b) => KeyedConversationId.Direct(Identity(a).PublicKey, Identity(b).PublicKey).ToString();

    /// <summary>The id (text) of a channel on a base64 PSK.</summary>
    public static string Channel(string name, string base64Psk) => ChannelSigner.ConversationId(name, MeshCrypto.ExpandPsk(base64Psk)).ToString();

    /// <summary>The id (text) of a channel's Direct side.</summary>
    public static string DirectSide(string name, string base64Psk)
        => KeyedConversationId.DirectChannel(DirectChannelKeys.Derive(name, MeshCrypto.ExpandPsk(base64Psk)).ChannelId).ToString();

    /// <summary>Teaches the node database the public key of identity <paramref name="seed"/> (as a NodeInfo would), so a DM with it has an id. Returns its node number.</summary>
    public static uint Learn(RelayMessenger.Client.Services.NodeService nodes, byte seed)
    {
        var who = Identity(seed);
        nodes.RecordContact(who.NodeNum, who.PublicKey, who.LongName, who.ShortName, 1);
        return who.NodeNum;
    }

    /// <summary>The id (text) of the DM of two identities, as a proof entry (a DM has no certificate).</summary>
    public static ConversationProof DmProof(byte a, byte b) => new(Dm(a, b));
}
