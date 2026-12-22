using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>
/// The one place that names a conversation for Relay Services and proves membership of it (docs/no-server-keys-plan.md §2.10):
/// a channel by its name, hash and signing key id (<see cref="ChannelSigner.ConversationId"/>), a DM by the two identity public
/// keys, ours and the other person's as the node record has it (<see cref="NodeService.GetPublicKey"/>). A DM whose other key
/// is not known has no id, so no history and no notifications until NodeInfo teaches the key: the key inside an id never
/// teaches the app a node's key. Certificates are made once per channel (<see cref="ChannelKeyring"/>).
/// </summary>
public sealed class ConversationIds(ChannelService channels, MeshIdentityService identity, NodeService nodes, ChannelKeyring keyring)
{
    /// <summary>The id of a thread: the channel as saved, or the DM with a node whose public key is known; null when there is none.</summary>
    public KeyedConversationId? For(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.DirectNode is { } peer) return Direct(peer);
        if (key.Channel is { } name && channels.Channels.FirstOrDefault(c => c.Name == name) is { } channel) return Channel(channel);
        return null;
    }

    /// <summary>A saved channel's id (keyless for one with no key); null for a name that is not valid.</summary>
    public KeyedConversationId? Channel(MeshChannel channel)
    {
        try { return keyring.IdOf(channel.Name, channel.Key); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>A channel as configured (<c>ChannelConfig.Psk</c> is base64); null for an invalid name or key.</summary>
    public KeyedConversationId? Channel(ChannelConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        try { return keyring.IdOf(config.Name.Trim(), MeshCrypto.ExpandPsk(config.Psk ?? "")); }
        catch (Exception ex) when (ex is ArgumentException or FormatException) { return null; }
    }

    /// <summary>The DM with <paramref name="peerNode"/>: null before our identity is loaded, while the node's key is not known, or for two keys with one node number.</summary>
    public KeyedConversationId? Direct(uint peerNode)
    {
        if (identity.Current is not { } me || nodes.GetPublicKey(peerNode) is not { } theirs) return null;
        try { return KeyedConversationId.Direct(me.PublicKey, theirs); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>The node number of the other person in <paramref name="dm"/>, or null when it is not ours.</summary>
    public uint? PeerNodeOf(KeyedConversationId dm)
    {
        ArgumentNullException.ThrowIfNull(dm);
        if (identity.Current is not { } me || dm.PeerOf(me.PublicKey) is not { } peer) return null;
        return MeshNodeNumber.FromPublicKey(peer);
    }

    /// <summary>The member certificate of this identity for the channel, standard base64; null for a keyless channel or before the identity is loaded.</summary>
    public string? CertificateOf(MeshChannel channel)
        => identity.Current is { } me ? keyring.CertificateOf(channel.Name, channel.Key, me.PublicKey) : null;

    /// <summary>The same for a channel as configured.</summary>
    public string? CertificateOf(ChannelConfig config)
    {
        if (identity.Current is not { } me) return null;
        try { return keyring.CertificateOf(config.Name.Trim(), MeshCrypto.ExpandPsk(config.Psk ?? ""), me.PublicKey); }
        catch (Exception ex) when (ex is ArgumentException or FormatException) { return null; }
    }

    /// <summary>
    /// The conversation with what proves we are in it: a channel's certificate, nothing for a DM (each side proves its own key). Null for
    /// a keyless channel and for a channel that is not saved here.
    /// </summary>
    public ConversationProof? ProofOf(KeyedConversationId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (id.IsDirect) return new ConversationProof(id.ToString());
        if (id.IsKeyless) return null;
        var channel = channels.Channels.FirstOrDefault(c => c.Name == id.ChannelName && Channel(c) == id);
        return channel is not null && CertificateOf(channel) is { } cert ? new ConversationProof(id.ToString(), cert) : null;
    }

    /// <summary>The proof of the conversation named by its text id, or null when it is not one of ours.</summary>
    public ConversationProof? ProofOf(string conversation)
        => KeyedConversationId.TryParse(conversation, out var id) ? ProofOf(id) : null;
}
