using System.Collections.Concurrent;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.Mesh;

/// <summary>
/// What the web app derives from a channel's name and PSK, kept in memory, for each of its two sides: the Broadcast side's
/// conversation id and member certificate (<see cref="ChannelSigner"/>, docs/no-server-keys-plan.md §2.3, §2.10), and the Direct
/// side's keys and member certificate (<see cref="DirectChannelKeys"/>, docs/conversation-modes-plan.md §5.2). Derived once per channel
/// (each side costs some HKDFs and an Ed25519 scalar multiplication), never per send, and never written anywhere: not to storage,
/// not to a server. The secret and the private halves stay in here.
/// </summary>
public sealed class ChannelKeyring
{
    /// <summary>Entries kept at most; older channels (a PSK changed, a channel removed) go when the cache is full.</summary>
    internal const int Capacity = 256;

    private sealed class Entry(KeyedConversationId id, ChannelSigningKey? key, DirectChannelKey directKey)
    {
        public KeyedConversationId Id { get; } = id;
        public ChannelSigningKey? Key { get; } = key;
        public DirectChannelKey DirectKey { get; } = directKey;
        // A certificate is made for one identity key; a new identity makes a new one.
        public (byte[] MemberKey, string Text)? Certificate { get; set; }
        public (byte[] MemberKey, string Text)? DirectProof { get; set; }
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>The channel's conversation id (keyless for an empty PSK). Throws <see cref="ArgumentException"/> for an invalid name.</summary>
    public KeyedConversationId IdOf(string name, ReadOnlySpan<byte> expandedPsk) => EntryOf(name, expandedPsk).Id;

    /// <summary>The channel's keys on <c>web/</c>; a channel without a PSK has them too. Throws <see cref="ArgumentException"/> for an invalid name.</summary>
    public DirectChannelKey DirectKeyOf(string name, ReadOnlySpan<byte> expandedPsk) => EntryOf(name, expandedPsk).DirectKey;

    /// <summary>
    /// The member certificate of the channel's Broadcast side (standard base64, 88 characters) for <paramref name="memberKey"/>, an
    /// identity public key, made once and kept; null for a keyless channel.
    /// </summary>
    public string? CertificateOf(string name, ReadOnlySpan<byte> expandedPsk, ReadOnlySpan<byte> memberKey)
    {
        var entry = EntryOf(name, expandedPsk);
        if (entry.Key is not { } key) return null;
        lock (entry)
        {
            if (entry.Certificate is not { } made || !memberKey.SequenceEqual(made.MemberKey))
                entry.Certificate = made = (memberKey.ToArray(), Convert.ToBase64String(ChannelSigner.SignMember(key, memberKey, name)));
            return made.Text;
        }
    }

    /// <summary>
    /// What the app shows the relay when it subscribes to the channel's Direct side (<see cref="DirectChannel.MemberProof"/>): the member
    /// certificate of <paramref name="memberKey"/>, the identity public key the connection proved, made once and kept.
    /// </summary>
    public string DirectProofOf(string name, ReadOnlySpan<byte> expandedPsk, ReadOnlySpan<byte> memberKey)
    {
        var entry = EntryOf(name, expandedPsk);
        lock (entry)
        {
            if (entry.DirectProof is not { } made || !memberKey.SequenceEqual(made.MemberKey))
                entry.DirectProof = made = (memberKey.ToArray(), DirectChannel.MemberProof(entry.DirectKey.ChannelId, DirectChannelKeys.SignMember(entry.DirectKey, memberKey)));
            return made.Text;
        }
    }

    private Entry EntryOf(string name, ReadOnlySpan<byte> expandedPsk)
    {
        ArgumentNullException.ThrowIfNull(name);
        var cacheKey = name + "\n" + Convert.ToBase64String(expandedPsk);
        if (_entries.TryGetValue(cacheKey, out var known)) return known;
        var made = new Entry(ChannelSigner.ConversationId(name, expandedPsk), ChannelSigner.Derive(expandedPsk), DirectChannelKeys.Derive(name, expandedPsk));
        if (_entries.Count >= Capacity) _entries.Clear();
        return _entries.GetOrAdd(cacheKey, made);
    }
}
