using System.Collections.Concurrent;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.Mesh;

/// <summary>
/// What the web app derives from a channel's PSK, kept in memory (docs/no-server-keys-plan.md §2.3, §2.10): the channel's
/// conversation id, its signing key pair and the member certificate of one identity. Derived once per channel (the key pair
/// costs an HKDF and an Ed25519 scalar multiplication), never per send, and never written anywhere: not to storage, not to a
/// server. The private half stays in here.
/// </summary>
public sealed class ChannelKeyring
{
    /// <summary>Entries kept at most; older channels (a PSK changed, a channel removed) go when the cache is full.</summary>
    internal const int Capacity = 256;

    private sealed record Entry(KeyedConversationId Id, ChannelSigningKey? Key)
    {
        // The certificate is made for one identity key; a new identity makes a new one.
        public byte[]? MemberKey { get; set; }
        public string? Certificate { get; set; }
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>The channel's conversation id (keyless for an empty PSK). Throws <see cref="ArgumentException"/> for an invalid name.</summary>
    public KeyedConversationId IdOf(string name, ReadOnlySpan<byte> expandedPsk) => EntryOf(name, expandedPsk).Id;

    /// <summary>The channel's signing key pair; null for a keyless channel.</summary>
    public ChannelSigningKey? KeyOf(string name, ReadOnlySpan<byte> expandedPsk) => EntryOf(name, expandedPsk).Key;

    /// <summary>
    /// The member certificate (standard base64, 88 characters) of <paramref name="memberKey"/>, an identity public key, made
    /// once and kept; null for a keyless channel.
    /// </summary>
    public string? CertificateOf(string name, ReadOnlySpan<byte> expandedPsk, ReadOnlySpan<byte> memberKey)
    {
        var entry = EntryOf(name, expandedPsk);
        if (entry.Key is not { } key) return null;
        lock (entry)
        {
            if (entry.Certificate is null || !memberKey.SequenceEqual(entry.MemberKey))
            {
                entry.Certificate = Convert.ToBase64String(ChannelSigner.SignMember(key, memberKey, name));
                entry.MemberKey = memberKey.ToArray();
            }
            return entry.Certificate;
        }
    }

    private Entry EntryOf(string name, ReadOnlySpan<byte> expandedPsk)
    {
        ArgumentNullException.ThrowIfNull(name);
        var cacheKey = name + "\n" + Convert.ToBase64String(expandedPsk);
        if (_entries.TryGetValue(cacheKey, out var known)) return known;
        var made = new Entry(ChannelSigner.ConversationId(name, expandedPsk), ChannelSigner.Derive(expandedPsk));
        if (_entries.Count >= Capacity) _entries.Clear();
        return _entries.GetOrAdd(cacheKey, made);
    }
}
