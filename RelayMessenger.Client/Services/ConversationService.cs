namespace RelayMessenger.Client.Services;

/// <summary>One row of the conversation list.</summary>
public sealed record ConversationSummary(
    ConversationKey Key,
    string Title,
    string? Subtitle,
    DateTime? LastMessageUtc,
    int UnreadCount);

/// <summary>
/// Builds the conversation list (channels + direct-message threads) from <see cref="MessageRouterService"/>
/// messages and keeps in-memory read markers so unread counts survive tab switches.
/// </summary>
public sealed class ConversationService : IDisposable
{
    private readonly MessageRouterService _router;
    private readonly ChannelService _channels;
    private readonly NodeService _nodes;
    private readonly object _gate = new();
    private readonly Dictionary<ConversationKey, DateTime> _readMarkers = new();
    private readonly MessageArchive? _archive;
    private readonly SavedList? _list;

    public ConversationService(MessageRouterService router, ChannelService channels, NodeService nodes, MessageArchive? archive = null, SavedList? list = null)
    {
        _list = list;
        _archive = archive;
        _router = router;
        _channels = channels;
        _nodes = nodes;
        _router.OnChatMessage += HandleChat;
        _router.OnSendQueueChanged += HandleChanged;
        _router.OnMessagesChanged += HandleChanged;
        _router.OnRequestDropped += DropRequest;
        _channels.OnChannelsChanged += HandleChanged;
        _channels.OnChannelReplaced += OnChannelReplaced;
        _nodes.OnNodesUpdated += HandleChanged;
        if (_archive is not null)
        {
            // The saved read markers: what was read stays read after a reload.
            if (_archive.IsLoaded) ApplyReadMarkers(); else _archive.Loaded += OnArchiveLoaded;
        }
        if (_list is not null) _ = KeepListAsync();
    }

    private void OnArchiveLoaded()
    {
        ApplyReadMarkers();
        OnChanged?.Invoke();
    }

    private void ApplyReadMarkers()
    {
        if (_archive is null) return;
        lock (_gate)
        {
            foreach (var (id, ms) in _archive.ReadMarkers)
            {
                if (MessageTombstones.KeyOf(id) is not { } key) continue;
                var t = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
                if (!_readMarkers.TryGetValue(key, out var cur) || t > cur) _readMarkers[key] = t;
            }
        }
    }

    private void SaveReadMarkers()
    {
        if (_archive is null) return;
        Dictionary<string, long> snapshot;
        lock (_gate)
        {
            snapshot = _readMarkers.ToDictionary(p => MessageTombstones.ConversationId(p.Key),
                p => new DateTimeOffset(DateTime.SpecifyKind(p.Value, DateTimeKind.Utc)).ToUnixTimeMilliseconds());
        }
        _archive.SaveReadMarkers(snapshot);
    }

    public event Action? OnChanged;

    public int TotalUnread => GetConversations().Sum(c => c.UnreadCount);

    public IReadOnlyList<ChatMessage> GetMessages(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _router.MessagesIn(key);
    }

    /// <summary>Makes a DM thread appear in the list even before it has messages.</summary>
    public void EnsureThread(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.DirectNode is not { } n) return;
        if (_router.OpenThread(n)) OnChanged?.Invoke();
    }

    public void MarkRead(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        // Received messages only: unread counts compare received messages with the marker, and our own message (stamped
        // by another clock than the gateways') must not move it past a reply that has not been seen yet.
        var latest = GetMessages(key).Where(m => !m.IsOutgoing).Select(m => m.TimestampUtc).DefaultIfEmpty(DateTime.MinValue).Max();
        bool changed;
        lock (_gate)
        {
            _readMarkers.TryGetValue(key, out var current);
            changed = latest > current;
            if (changed) _readMarkers[key] = latest;
        }
        if (changed) { SaveReadMarkers(); HandleChanged(); }
    }

    /// <summary>
    /// Sets the conversation's read marker to relay time <paramref name="relayMs"/> (Unix ms) unless it is already later:
    /// what the conversation held up to then counts as read. A conversation that joins history sync gets the join time, so
    /// its older history arrives already read (docs/history-sync-plan.md §4, Joining).
    /// </summary>
    public void SetReadMarker(ConversationKey key, long relayMs)
    {
        ArgumentNullException.ThrowIfNull(key);
        var time = DateTimeOffset.FromUnixTimeMilliseconds(relayMs).UtcDateTime;
        bool changed;
        lock (_gate)
        {
            _readMarkers.TryGetValue(key, out var current);
            changed = time > current;
            if (changed) _readMarkers[key] = time;
        }
        if (changed) { SaveReadMarkers(); HandleChanged(); }
    }

    /// <summary>Tests: the conversation's read marker, null for none.</summary>
    internal DateTime? ReadMarkerOf(ConversationKey key) { lock (_gate) return _readMarkers.TryGetValue(key, out var at) ? at : null; }

    /// <summary>
    /// The one list (docs/conversation-modes-plan.md §9): channels and messages together, the newest message first. What has no
    /// message stands at the end, by name.
    /// </summary>
    public IReadOnlyList<ConversationSummary> GetConversations()
    {
        if (SavedCards is { } saved) return FromSaved(saved);
        var channels = _channels.Configs.Select(c =>
        {
            var key = ConversationKey.ForChannel(c.Name);
            return Summarize(key, c.Name, _router.MessagesIn(key));
        });

        var nodes = new HashSet<uint>(_router.OpenedThreads);
        nodes.UnionWith(_router.DirectPeers());
        var messages = nodes.Select(n =>
        {
            var key = ConversationKey.ForDirect(n);
            return Summarize(key, TitleFor(n), _router.MessagesIn(key));
        });

        return InOrder(channels.Concat(messages));
    }

    // ---- The saved list: what a start shows until the nodes and the messages are read ----

    private static readonly TimeSpan SaveAfter = TimeSpan.FromSeconds(2);
    private bool _saveDue;

    // What was saved, while it stands for what is still being read.
    private IReadOnlyDictionary<ConversationKey, SavedCard>? SavedCards => _router.IsRestored ? null : _list?.Cards;

    private List<ConversationSummary> FromSaved(IReadOnlyDictionary<ConversationKey, SavedCard> saved)
        // The channels are read already, and they say which there are.
        => InOrder(_channels.Configs.Select(c => ConversationKey.ForChannel(c.Name)).Concat(saved.Keys.Where(k => k.IsMessage)).Distinct()
            .Select(k => saved.GetValueOrDefault(k) is { } c
                ? new ConversationSummary(k, c.Title, c.Subtitle, c.LastMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null, c.Unread)
                : new ConversationSummary(k, k.Channel ?? "", null, null, 0)));

    private static List<ConversationSummary> InOrder(IEnumerable<ConversationSummary> list)
        => list.OrderByDescending(s => s.LastMessageUtc ?? DateTime.MinValue).ThenBy(s => s.Title, StringComparer.OrdinalIgnoreCase).ToList();

    private async Task KeepListAsync()
    {
        await _router.WhenRestoredAsync().ConfigureAwait(false);
        await SaveListSoonAsync().ConfigureAwait(false);
    }

    private async Task SaveListSoonAsync()
    {
        if (_list is null || _saveDue || !_router.IsRestored) return;
        _saveDue = true;
        await Task.Delay(SaveAfter).ConfigureAwait(false);
        _saveDue = false;
        await SaveListAsync().ConfigureAwait(false);
    }

    /// <summary>Saves the list as it is now (<see cref="SavedList"/>); also when the page is hidden.</summary>
    public Task SaveListAsync()
        => _list is null || !_router.IsRestored ? Task.CompletedTask : _list.SaveAsync(GetConversations().Select(c => new SavedCard(MessageTombstones.ConversationId(c.Key), c.Title, c.Subtitle,
            c.LastMessageUtc is { } at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)).ToUnixTimeMilliseconds() : null, c.UnreadCount,
            c.Key.DirectNode is { } n ? ShortNameOf(n) : null)).ToArray());

    /// <summary>A person's short name, also while the nodes are still being read. Null when unknown.</summary>
    public string? ShortNameOf(uint node) => _nodes.GetUser(node)?.ShortName ?? SavedCards?.GetValueOrDefault(ConversationKey.ForDirect(node))?.ShortName;

    /// <summary>
    /// Deletes a removed channel's messages and read marker. Does nothing while another configured channel still
    /// uses the name (threads are keyed by name). Returns the number of messages deleted.
    /// </summary>
    public int ForgetChannel(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (_channels.Configs.Any(c => c.Name == name)) return 0;
        var removed = _router.RemoveChannelMessages(name);
        ForgetReadMarker(name);
        HandleDeleted();
        return removed;
    }

    // Not before the saved markers are read: saving now would write the few there are over all of them.
    private void OnChannelReplaced(string channel) => _ = ForgetReplacedAsync(channel);

    private async Task ForgetReplacedAsync(string channel)
    {
        await _router.WhenRestoredAsync().ConfigureAwait(false);
        ForgetReadMarker(channel);
    }

    private void ForgetReadMarker(string channel)
    {
        lock (_gate) { _readMarkers.Remove(ConversationKey.ForChannel(channel)); }
        SaveReadMarkers();
    }

    // ---- Deleting (as in the Meshtastic app): gone on this device, and relay history or a re-sent copy must not bring it back ----

    /// <summary>
    /// Deletes conversations: a DM thread disappears from the list, a channel's thread is emptied (the channel stays).
    /// Returns the number of messages deleted.
    /// </summary>
    public int DeleteConversations(IEnumerable<ConversationKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return RemoveConversations(keys.ToHashSet(), remember: true);
    }

    /// <param name="remember">The user deleted them, so stored history must not bring them back. That list is bounded: what the app drops by itself stays out of it.</param>
    private int RemoveConversations(HashSet<ConversationKey> set, bool remember)
    {
        if (set.Count == 0) return 0;
        var removed = _router.RemoveMessages(m => set.Contains(KeyOf(m)));
        var upTo = _router.RelayNowUtc;
        if (removed.Count > 0 && removed.Max(m => m.TimestampUtc) > upTo) upTo = removed.Max(m => m.TimestampUtc);
        lock (_gate)
        {
            foreach (var k in set)
            {
                _readMarkers.Remove(k);
            }
        }
        _router.ForgetDelivery(set.Where(k => k.DirectNode.HasValue).Select(k => k.DirectNode!.Value));
        if (_archive is not null)
        {
            if (remember) foreach (var k in set) _archive.Tombstones.DeleteConversation(k, upTo);
            SaveReadMarkers();
        }
        HandleDeleted();
        return removed.Count;
    }

    /// <summary>Deletes single messages. Returns how many were deleted.</summary>
    public int DeleteMessages(IEnumerable<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var keys = messages.Select(m => (m.From, m.PacketId)).ToHashSet();
        if (keys.Count == 0) return 0;
        var removed = _router.RemoveMessages(m => keys.Contains((m.From, m.PacketId)));
        _archive?.Tombstones.AddMessages(keys);
        HandleDeleted();
        return removed.Count;
    }

    /// <summary>Deletes every message and every DM thread; channels stay, empty. Returns how many messages were deleted.</summary>
    public async Task<int> DeleteAllAsync()
    {
        var removed = _router.RemoveMessages(_ => true);
        lock (_gate) { _readMarkers.Clear(); }
        await _router.ForgetAllDeliveryAsync().ConfigureAwait(false);
        if (_archive is not null)
        {
            var upTo = _router.RelayNowUtc;
            if (removed.Count > 0 && removed.Max(m => m.TimestampUtc) > upTo) upTo = removed.Max(m => m.TimestampUtc);
            _archive.Tombstones.DeleteAll(upTo);
            await _archive.ClearAsync().ConfigureAwait(false);
        }
        HandleDeleted();
        return removed.Count;
    }

    private static ConversationKey KeyOf(ChatMessage m)
        => m.IsMessage ? ConversationKey.ForDirect(m.IsOutgoing ? m.To : m.From) : ConversationKey.ForChannel(m.Channel ?? "");

    /// <summary>
    /// A DM's title: the recorded name; for a request that has none, the newest name its texts carried; else the node id.
    /// </summary>
    public string TitleFor(uint nodeNum)
        => _nodes.GetUser(nodeNum)?.LongName is { Length: > 0 } || !_router.IsRequest(nodeNum) ? _nodes.DisplayName(nodeNum)
            : _router.RequestName(nodeNum) ?? _nodes.DisplayName(nodeNum);

    /// <summary>
    /// Deny: the request and its texts are deleted as deleting a conversation does, and nothing is sent. There is no block list:
    /// the next text from that sender is a new request. Nothing when no request of that sender waits. Right after the start it waits for the
    /// messages kept on this device, or they would come back as a conversation nobody denied.
    /// </summary>
    public async Task DenyRequestAsync(uint peer)
    {
        await _router.WhenRestoredAsync().ConfigureAwait(false);
        if (_router.IsRequest(peer)) DeleteConversations([ConversationKey.ForDirect(peer)]);
    }

    /// <summary>Whether this DM is a request that still waits for the user's answer.</summary>
    public bool IsRequest(uint peer) => _router.IsRequest(peer);

    /// <summary>Approve: the request is a DM as any other (<see cref="MessageRouterService.ApproveRequestAsync"/>).</summary>
    public async Task ApproveRequestAsync(uint peer)
    {
        await _router.ApproveRequestAsync(peer).ConfigureAwait(false);
        OnChanged?.Invoke();
    }

    // Too many requests wait: the oldest gives way. Not remembered, or a flood of them would push out what the user deleted.
    private void DropRequest(uint peer) => RemoveConversations([ConversationKey.ForDirect(peer)], remember: false);

    public string TitleFor(ConversationKey key) => SavedCards?.GetValueOrDefault(key) is { } card ? card.Title : key.DirectNode is { } n ? TitleFor(n) : key.Channel ?? "";

    /// <summary>Whether a message is a location share: a DM text that is exactly the share text of its own sender.</summary>
    public static bool IsShare(ChatMessage m) => m.IsMessage && !m.IsReaction && LocationShare.IsShareBy(m.Text, m.From);

    /// <summary>
    /// The words a message shows where it is not drawn as a bubble (a reply's quote, the "Replying to" bar, Copy): the share
    /// words for a share, else the text with mentions as names. <paramref name="senderName"/> names the sender of a share.
    /// </summary>
    public static string ShownText(ChatMessage m, Func<uint, string?> mentionName, string senderName)
    {
        ArgumentNullException.ThrowIfNull(m);
        return IsShare(m) ? LocationShare.Words(senderName, m.IsOutgoing) : Mentions.Replace(m.Text, mentionName);
    }

    /// <summary>
    /// A mentioned node's current name, as the Meshtastic Android app shows it: the long name, else the short name; null when
    /// unknown. Our own node is named from our identity: our own packets never enter the node directory.
    /// </summary>
    public string? MentionName(uint node)
    {
        var (longName, shortName) = _router.Me is { } me && me.NodeNum == node ? (me.LongName, me.ShortName)
            : _nodes.GetUser(node) is { } u ? (u.LongName, u.ShortName) : (null, null);
        return !string.IsNullOrWhiteSpace(longName) ? longName : !string.IsNullOrWhiteSpace(shortName) ? shortName : null;
    }

    /// <summary>The shown words of a message (see the static overload), the sender named as the thread names them.</summary>
    public string ShownText(ChatMessage m)
        => ShownText(m, MentionName, _nodes.GetUser(m.From)?.LongName is { Length: > 0 } n ? n : m.FromName);

    private ConversationSummary Summarize(ConversationKey key, string title, IReadOnlyList<ChatMessage> msgs)
    {
        DateTime marker;
        lock (_gate) { _readMarkers.TryGetValue(key, out marker); }
        var (last, unread) = Count(msgs, marker);
        string? subtitle = null;
        if (last is not null)
        {
            var who = last.IsOutgoing ? "You" : _nodes.GetUser(last.From)?.LongName is { Length: > 0 } n ? n : last.FromName;
            subtitle = last.IsReaction ? $"{who} reacted {last.Text}"
                : IsShare(last) ? LocationShare.Words(who, last.IsOutgoing)
                : $"{who}: {Mentions.Replace(last.Text, MentionName)}";
        }
        return new ConversationSummary(key, title, subtitle, last?.TimestampUtc, unread);
    }

    /// <summary>
    /// The message a card shows (the last one that counts) and how many received ones after <paramref name="marker"/> are unread.
    /// A reaction counts only when it is someone's on one of our messages (docs/reactions-plan.md), and that somebody shared a link never does.
    /// </summary>
    internal static (ChatMessage? Last, int Unread) Count(IReadOnlyList<ChatMessage> msgs, DateTime marker)
    {
        // Whether a message counts for the list (unread, preview, time): every text, and someone's reaction on one of ours. Ours
        // are looked up once, at the first reaction met, not once per reaction.
        IReadOnlySet<uint>? ours = null;
        bool Counts(ChatMessage m) => !m.IsLinkNote && (!m.IsReaction || !m.IsOutgoing && (ours ??= MessageReactions.OursIn(msgs)).Contains(m.ReplyId));

        ChatMessage? last = null;
        for (var i = msgs.Count - 1; i >= 0 && last is null; i--)
            if (Counts(msgs[i])) last = msgs[i];
        // Sorted by time: only what came after the marker is looked at.
        var unread = 0;
        for (var i = msgs.Count - 1; i >= 0 && msgs[i].TimestampUtc > marker; i--)
            if (!msgs[i].IsOutgoing && Counts(msgs[i])) unread++;
        return (last, unread);
    }

    private void HandleChat(ChatMessage _) => HandleChanged();

    private void HandleChanged()
    {
        OnChanged?.Invoke();
        _ = SaveListSoonAsync();
    }

    // What was deleted must not stand in the saved list any longer, whatever happens to the page next.
    private void HandleDeleted()
    {
        OnChanged?.Invoke();
        _ = SaveListAsync();
    }

    public void Dispose()
    {
        _router.OnChatMessage -= HandleChat;
        _router.OnSendQueueChanged -= HandleChanged;
        _router.OnMessagesChanged -= HandleChanged;
        _router.OnRequestDropped -= DropRequest;
        if (_archive is not null) _archive.Loaded -= OnArchiveLoaded;
        _channels.OnChannelsChanged -= HandleChanged;
        _channels.OnChannelReplaced -= OnChannelReplaced;
        _nodes.OnNodesUpdated -= HandleChanged;
    }
}
