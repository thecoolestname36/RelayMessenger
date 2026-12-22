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
/// Channels as the web app makes them (<see cref="ChannelSigner"/>): the id carries the channel's public signing key, and a
/// member's certificate is made with the key kept here by id. A channel nobody made here has no certificate.
/// </summary>
internal static class Chans
{
    private static readonly ConcurrentDictionary<string, (ChannelSigningKey Key, byte[] Psk)> Made = new();

    public static KeyedConversationId Make(string name, byte[] psk)
    {
        var id = ChannelSigner.ConversationId(name, psk);
        if (ChannelSigner.Derive(psk) is { } key) Made[id.KeyId!] = (key, psk);
        return id;
    }

    /// <summary>The same name and hash on another key: another group that chose the same name.</summary>
    public static KeyedConversationId Sibling(KeyedConversationId id)
    {
        var psk = (byte[])Made[id.KeyId!].Psk.Clone();
        psk[0] ^= 1; psk[1] ^= 1; // the hash is the xor of the name and the key bytes: it does not change
        var other = Make(id.ChannelName!, psk);
        Assert.Equal(id.ChannelHash, other.ChannelHash);
        return other;
    }

    /// <summary>The member certificate of <paramref name="who"/> for a channel; null for a DM or a channel not made here.</summary>
    public static string? Proof(Person who, KeyedConversationId id)
        => !id.IsDirect && id.KeyId is { } keyId && Made.TryGetValue(keyId, out var made)
            ? Convert.ToBase64String(ChannelSigner.SignMember(made.Key, who.PublicKey, id.ChannelName!))
            : null;

    public static ConversationProof Entry(Person who, KeyedConversationId id) => new(id.ToString(), Proof(who, id));

    public static PageConversation Page(Person who, KeyedConversationId id, long? fromMs = null) => new(id.ToString(), fromMs, Proof(who, id));

    public static LeaseBody Lease(Person who, KeyedConversationId id) => new(id.ToString(), Proof(who, id));

    public static AdminKeepBody Keep(Person member, KeyedConversationId id) => new(id.ToString(), member.Key, Proof(member, id) ?? "");

    public static HistorySyncRequest Sync(Person who, params KeyedConversationId[] ids) => new(ids.Select(i => Entry(who, i)).ToArray());
}
