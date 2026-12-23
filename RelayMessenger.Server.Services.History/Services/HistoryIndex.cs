using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>
/// An immutable view of some conversations, by id and by storage bucket: those approved for history, or those a rule is asked about.
/// The two are not the same question. <b>Who is served goes by the whole id</b> (<see cref="Contains"/>), <b>what is stored by the
/// bucket</b> (<see cref="Owns"/>): on <c>msh/</c> only a channel's name and hash can be seen, and a channel with another key, or one
/// with no key, may have the same two.
/// </summary>
public sealed class HistoryIndex
{
    private readonly HashSet<KeyedConversationId> _ids;
    private readonly HashSet<ConversationId> _buckets;

    public HistoryIndex(IEnumerable<KeyedConversationId> ids)
    {
        _ids = [.. ids];
        _buckets = [.. _ids.SelectMany(BucketsOf)];
    }

    /// <summary>
    /// Where a conversation's packets are: a side of a channel has one bucket. A message conversation has two, its key pair and the node
    /// pair of its two keys (what a radio or an unproven session sent carries no key), which another one with the same node numbers shares.
    /// </summary>
    public static IEnumerable<ConversationId> BucketsOf(KeyedConversationId id)
    {
        yield return id.Bucket;
        if (id.Bucket.NodeBucket is { } nodes) yield return nodes;
    }

    public IReadOnlyCollection<KeyedConversationId> Ids => _ids;

    /// <summary>Exactly this id is one of them: the name, the hash and the key.</summary>
    public bool Contains(KeyedConversationId id) => _ids.Contains(id);

    /// <summary>One of them has its packets in this bucket.</summary>
    public bool Owns(ConversationId bucket) => _buckets.Contains(bucket);

    /// <summary>Those that have their packets in this bucket.</summary>
    public IEnumerable<KeyedConversationId> OwnersOf(ConversationId bucket) => _ids.Where(id => BucketsOf(id).Contains(bucket));

    /// <summary>The message conversations that name <paramref name="key"/> (32 bytes), sorted by text.</summary>
    public IReadOnlyList<KeyedConversationId> MessagesOf(byte[] key)
        => _ids.Where(id => id.IncludesKey(key)).OrderBy(id => id.ToString(), StringComparer.Ordinal).ToArray();
}
