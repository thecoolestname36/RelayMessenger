using System.Collections.Concurrent;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Parameters;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>A person: an identity by a real public key, so that its node number is the key's.</summary>
internal sealed record Person(byte[] PublicKey)
{
    public string Key => Convert.ToBase64String(PublicKey);
    public string Hex => Convert.ToHexStringLower(PublicKey);
    public uint Node => MeshNodeNumber.FromPublicKey(PublicKey);
    public HistoryCaller Caller => new(Key);

    public static Person New()
    {
        while (true)
        {
            var person = new Person(RandomNumberGenerator.GetBytes(32));
            if (MeshNodeNumber.IsUsable(person.Node)) return person;
        }
    }

    public static Person FromPrivate(byte[] priv) => new(new X25519PrivateKeyParameters(priv, 0).GeneratePublicKey().GetEncoded());

    /// <summary>The DM of two people, by their keys.</summary>
    public static KeyedConversationId Dm(Person a, Person b) => KeyedConversationId.Direct(a.PublicKey, b.PublicKey);
}

/// <summary>
/// Channels as the web app makes them: a channel's Broadcast side (<see cref="ChannelSigner"/>) and its Direct side
/// (<see cref="DirectChannelKeys"/>), each with a key of its own, kept here by id so that a member's certificates can be made. A
/// channel nobody made here has none.
/// </summary>
internal static class Chans
{
    private sealed record Channel(string Name, byte[] Psk, ChannelSigningKey? Broadcast, DirectChannelKey Direct);

    private static readonly ConcurrentDictionary<KeyedConversationId, Channel> Made = new();

    /// <summary>The channel's Broadcast side.</summary>
    public static KeyedConversationId Make(string name, byte[] psk)
    {
        var id = ChannelSigner.ConversationId(name, psk);
        var channel = new Channel(name, psk, ChannelSigner.Derive(psk), DirectChannelKeys.Derive(name, psk));
        Made[id] = channel;
        Made[KeyedConversationId.DirectChannel(channel.Direct.ChannelId)] = channel;
        return id;
    }

    /// <summary>The Direct side of the channel with this Broadcast side.</summary>
    public static KeyedConversationId DirectSide(KeyedConversationId broadcastSide) => KeyedConversationId.DirectChannel(Made[broadcastSide].Direct.ChannelId);

    /// <summary>The same name and hash on another key: another group that chose the same name.</summary>
    public static KeyedConversationId Sibling(KeyedConversationId id)
    {
        var psk = (byte[])Made[id].Psk.Clone();
        psk[0] ^= 1; psk[1] ^= 1; // the hash is the xor of the name and the key bytes: it does not change
        var other = Make(id.ChannelName!, psk);
        Assert.Equal(id.Bucket, other.Bucket);
        return other;
    }

    /// <summary>The member certificate of <paramref name="who"/> for this side of a channel; null for a message, and where there is no key.</summary>
    public static string? Proof(Person who, KeyedConversationId id)
        => !Made.TryGetValue(id, out var channel) ? null
            : id.ChannelId is not null ? Convert.ToBase64String(DirectChannelKeys.SignMember(channel.Direct, who.PublicKey))
            : channel.Broadcast is { } key ? Convert.ToBase64String(ChannelSigner.SignMember(key, who.PublicKey, channel.Name))
            : null;

    public static ConversationProof Entry(Person who, KeyedConversationId id) => new(id.ToString(), Proof(who, id));

    public static PageConversation Page(Person who, KeyedConversationId id, long? fromMs = null) => new(id.ToString(), fromMs, Proof(who, id));

    public static HistorySyncRequest Sync(Person who, params KeyedConversationId[] ids) => new(ids.Select(i => Entry(who, i)).ToArray());
}
