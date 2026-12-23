using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.History;

/// <summary>
/// Which cursors the server still needs (docs/dm-history-cursors-plan.md §2.5): a cursor lets the server delete the packets
/// of a stored DM that this device has, so one is due after a sync (the store may have started over) and once a packet of
/// that DM arrived above the last one. What arrives elsewhere on the mesh moves the time this device has everything up to,
/// but gives the server nothing to delete, so it sends nothing. Pure, not thread safe.
/// </summary>
internal sealed class DmCursors
{
    private readonly Dictionary<string, long> _taken = new(StringComparer.Ordinal);    // per DM, what the server last took
    private readonly Dictionary<string, long> _newest = new(StringComparer.Ordinal);   // per DM, its newest packet handled here

    /// <summary>A packet of the DM (its id in text form) was handled, live or from a page.</summary>
    public void PacketHandled(string dm, long relayTimeMs)
    {
        if (!_newest.TryGetValue(dm, out var newest) || relayTimeMs > newest) _newest[dm] = relayTimeMs;
    }

    /// <summary>The server took these.</summary>
    public void Taken(IEnumerable<HistoryCursor> cursors)
    {
        foreach (var c in cursors) _taken[c.Conversation] = c.UpToMs;
    }

    /// <summary>A sync was answered: every stored DM's cursor goes again.</summary>
    public void Reset() => _taken.Clear();

    /// <summary>The cursors to send now. Channels never get one. <paramref name="haveUpTo"/>: null while it is not known.</summary>
    public HistoryCursor[] Due(IEnumerable<ConversationStatus> statuses, Func<string, long?> haveUpTo)
    {
        var due = new List<HistoryCursor>();
        foreach (var s in statuses)
        {
            if (!s.Stored || !KeyedConversationId.TryParse(s.Conversation, out var id) || !id.IsMessage) continue;
            if (haveUpTo(s.Conversation) is not { } upTo) continue;
            if (_taken.TryGetValue(s.Conversation, out var taken) && (upTo <= taken || _newest.GetValueOrDefault(s.Conversation) <= taken)) continue;
            due.Add(new HistoryCursor(s.Conversation, upTo));
        }
        return due.ToArray();
    }
}
