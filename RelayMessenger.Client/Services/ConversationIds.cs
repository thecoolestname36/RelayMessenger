using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>Whether the two sides a request names are one channel (<see cref="ConversationIds.Compare"/>).</summary>
public enum ChannelSides
{
    /// <summary>They are, or there is only one to look at.</summary>
    Same,
    /// <summary>They are not: whoever asked put two channels together.</summary>
    Different,
    /// <summary>This device has neither channel, so it cannot tell.</summary>
    Unknown,
}

/// <summary>
/// The one place that names a conversation for Relay Services and proves membership of it (docs/no-server-keys-plan.md §2.10):
/// a channel by its name, hash and signing key id (<see cref="ChannelSigner.ConversationId"/>), a DM by the two identity public
/// keys, ours and the other person's as the node record has it (<see cref="NodeService.GetPublicKey"/>). A DM whose other key
/// is not known has no id, so no history and no notifications until NodeInfo teaches the key: the key inside an id never
/// teaches the app a node's key. Certificates are made once per channel (<see cref="ChannelKeyring"/>).
/// <para>
/// A channel has two sides (docs/conversation-modes-plan.md §6): its Direct side, which tells no name, and its Broadcast side, which
/// does. The server is told the second only where that gives nothing away (<see cref="TellsBothSides"/>): the channel has a public key or
/// none, or something of it was on <c>msh/</c> already: it has a number, or <paramref name="heardOnAir"/> (by channel name) says that a
/// Broadcast message was seen in it.
/// </para>
/// </summary>
public sealed class ConversationIds(ChannelService channels, MeshIdentityService identity, NodeService nodes, ChannelKeyring keyring,
    Func<string, bool>? heardOnAir = null)
{
    /// <summary>
    /// The id a thread is approved by: the Direct side of the channel as saved, or the DM with a node whose public key is known;
    /// null when there is none.
    /// </summary>
    public KeyedConversationId? For(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.DirectNode is { } peer) return Direct(peer);
        if (key.Channel is { } name && channels.Find(name) is { } channel) return DirectSide(channel);
        return null;
    }

    /// <summary>
    /// Every id the server is told a thread by, the one of <see cref="For"/> first: a channel's Direct side, and its Broadcast side
    /// where the server may know it (<see cref="TellsBothSides"/>). A DM has one. Empty when it has none.
    /// </summary>
    public IReadOnlyList<KeyedConversationId> SidesOf(ConversationKey key)
    {
        if (For(key) is not { } first) return [];
        return key.Channel is { } name && channels.Find(name) is { } channel && TellsBothSides(channel) && Channel(channel) is { } broadcast
            ? [first, broadcast]
            : [first];
    }

    /// <summary>
    /// The server may be told the Broadcast side, which carries the channel's name: anybody can have a channel with a public key or none, or
    /// something of this one was on <c>msh/</c> already, as far as this device knows. Without that side what radios write is not stored.
    /// </summary>
    public bool TellsBothSides(ChannelConfig channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return HasOpenKey(channel) || channel.Number is not null || heardOnAir?.Invoke(channel.Name) == true;
    }

    /// <summary>A key everybody knows, or none: the channel's name is no secret either.</summary>
    public static bool HasOpenKey(ChannelConfig channel) => ChannelKey.KindOf(channel.Psk) is ChannelKeyKind.Public or ChannelKeyKind.None;

    /// <summary>A channel's Direct side; null for a name or key that is not valid.</summary>
    public KeyedConversationId? DirectSide(ChannelConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return Saved().Sides.TryGetValue(config, out var known) ? known : MakeDirectSide(config);
    }

    private KeyedConversationId? MakeDirectSide(ChannelConfig config)
        => DirectKeyOf(config) is { } key ? KeyedConversationId.DirectChannel(key.ChannelId) : null;

    // The Direct sides of the saved channels, both ways round. The conversation list asks for them on every render, so they are made once for
    // each saved list (which is never changed, only replaced).
    private sealed record Index(IReadOnlyList<ChannelConfig> Of, Dictionary<ChannelConfig, KeyedConversationId?> Sides, Dictionary<string, ChannelConfig> ByChannelId);

    private volatile Index? _saved;

    private Index Saved()
    {
        var configs = channels.Configs;
        if (_saved is { } saved && ReferenceEquals(saved.Of, configs)) return saved;
        var next = new Index(configs, new(), new(StringComparer.Ordinal));
        foreach (var config in configs)
        {
            var side = MakeDirectSide(config);
            next.Sides[config] = side;
            if (side?.ChannelId is { } id) next.ByChannelId.TryAdd(id, config);
        }
        return _saved = next;
    }

    /// <summary>The thread a conversation id names on this device (either side of a saved channel, or a DM of ours), or null.</summary>
    public ConversationKey? KeyOf(KeyedConversationId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (id.IsMessage) return PeerNodeOf(id) is { } peer ? ConversationKey.ForDirect(peer) : null;
        return ConfigOf(id) is { } config ? ConversationKey.ForChannel(config.Name) : null;
    }

    private ChannelConfig? ConfigOf(KeyedConversationId id)
        => id.ChannelId is { } channelId
            ? Saved().ByChannelId.GetValueOrDefault(channelId)
            : channels.Configs.FirstOrDefault(c => c.Name == id.ChannelName && Channel(c) == id);

    /// <summary>
    /// Whether what an admin is asked about is one channel. The two sides of a channel are made from the same name and key, but with public
    /// keys that show nothing of it, so the server takes the asker's word. Only a device that has the channel can check, and any device for a
    /// key everybody has (the default keys, or none). Of a channel named by its Direct side alone the asker says the other one by its
    /// <paramref name="thumbprint"/> (<see cref="ChannelThumbprint"/>).
    /// </summary>
    public ChannelSides Compare(IReadOnlyList<KeyedConversationId> sides, string? thumbprint = null)
    {
        ArgumentNullException.ThrowIfNull(sides);
        if (sides.FirstOrDefault(s => s.ChannelId is not null) is not { } direct) return ChannelSides.Same;
        if (sides.FirstOrDefault(s => s.ChannelName is not null) is not { } broadcast)
            return thumbprint is not null && ConfigOf(direct) is { } known && ThumbprintOf(known) != thumbprint ? ChannelSides.Different : ChannelSides.Same;
        if ((ConfigOf(broadcast) ?? WithPublicKey(broadcast)) is { } channel)
            return Channel(channel) == broadcast && DirectSide(channel) == direct ? ChannelSides.Same : ChannelSides.Different;
        return ConfigOf(direct) is null ? ChannelSides.Unknown : ChannelSides.Different;
    }

    /// <summary>What the server is told of a channel's Broadcast side while it is not told the side itself; null for a name or key that is not valid.</summary>
    public string? ThumbprintOf(ChannelConfig channel) => Channel(channel) is { } broadcast ? ChannelThumbprint.Of(broadcast) : null;

    // The channel a Broadcast side names, when everybody can make it: no key, or a default key.
    private static ChannelConfig? WithPublicKey(KeyedConversationId broadcast)
    {
        if (broadcast.IsKeyless) return new ChannelConfig(broadcast.ChannelName!, "");
        for (var last = 0; last < PublicChannelKeys.KeyIds.Count; last++)
        {
            if (PublicChannelKeys.KeyIds[last] != broadcast.KeyId) continue;
            var key = MeshCrypto.ExpandPsk(ChannelService.DefaultPsk);
            key[^1] = (byte)last;
            return new ChannelConfig(broadcast.ChannelName!, Convert.ToBase64String(key));
        }
        return null;
    }

    /// <summary>Every id the conversation can go by, to look it up on this device: a channel's two sides, also where the server was never told the second.</summary>
    public IReadOnlyCollection<string> AllIdsOf(ConversationKey key)
        => key.Channel is { } name && channels.Find(name) is { } channel
            ? new[] { DirectSide(channel), Channel(channel) }.OfType<KeyedConversationId>().Select(i => i.ToString()).ToArray()
            : For(key) is { } id ? [id.ToString()] : [];

    private DirectChannelKey? DirectKeyOf(ChannelConfig config)
    {
        try { return keyring.DirectKeyOf(config.Name.Trim(), MeshCrypto.ExpandPsk(config.Psk ?? "")); }
        catch (Exception ex) when (ex is ArgumentException or FormatException) { return null; }
    }

    /// <summary>The member certificate of the channel's Direct side, standard base64; null before the identity is loaded.</summary>
    public string? DirectCertificateOf(ChannelConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (identity.Current is not { } me || DirectKeyOf(config) is null) return null;
        var shown = keyring.DirectProofOf(config.Name.Trim(), MeshCrypto.ExpandPsk(config.Psk ?? ""), me.PublicKey);
        return DirectChannel.TryParseMemberProof(shown, out _, out var certificate) ? Convert.ToBase64String(certificate) : null;
    }

    /// <summary>The Broadcast side of a channel as configured (<c>ChannelConfig.Psk</c> is base64); null for an invalid name or key.</summary>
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
        return nodes.NodeOf(peer);
    }

    /// <summary>The member certificate of this identity for the channel's Broadcast side, standard base64; null for a keyless channel or before the identity is loaded.</summary>
    public string? CertificateOf(ChannelConfig config)
    {
        if (identity.Current is not { } me) return null;
        try { return keyring.CertificateOf(config.Name.Trim(), MeshCrypto.ExpandPsk(config.Psk ?? ""), me.PublicKey); }
        catch (Exception ex) when (ex is ArgumentException or FormatException) { return null; }
    }

    /// <summary>
    /// The conversation with what proves we are in it: a channel's certificate for that side; nothing for a DM (each side proves its own
    /// key) and for the Broadcast side of a channel with no key, which is public. Null for a channel that is not saved here.
    /// </summary>
    public ConversationProof? ProofOf(KeyedConversationId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (id.IsMessage) return new ConversationProof(id.ToString());
        return ConfigOf(id) is { } channel ? ProofFor(channel, id) : null;
    }

    /// <summary>The same for a side of <paramref name="channel"/>, saved or not (an admin approves a channel by its name and key alone).</summary>
    public ConversationProof? ProofFor(ChannelConfig channel, KeyedConversationId side)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(side);
        if (side.IsKeyless) return new ConversationProof(side.ToString());
        var certificate = side.ChannelId is null ? CertificateOf(channel) : DirectCertificateOf(channel);
        return certificate is null ? null : new ConversationProof(side.ToString(), certificate);
    }

    /// <summary>The proof of the conversation named by its text id, or null when it is not one of ours.</summary>
    public ConversationProof? ProofOf(string conversation)
        => KeyedConversationId.TryParse(conversation, out var id) ? ProofOf(id) : null;
}
