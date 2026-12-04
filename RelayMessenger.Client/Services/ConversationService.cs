namespace RelayMessenger.Client.Services;

/// <summary>One row of the conversation list.</summary>
public sealed record ConversationSummary(
    ConversationKey Key,
    string Title,
    string? Subtitle,
    DateTime? LastMessageUtc,
    int UnreadCount,
    bool CanSend);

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
    private readonly HashSet<uint> _openedThreads = new();

    public ConversationService(MessageRouterService router, ChannelService channels, NodeService nodes)
    {
        _router = router;
        _channels = channels;
        _nodes = nodes;
        _router.OnChatMessage += HandleChat;
        _router.OnSendQueueChanged += HandleChanged;
        _channels.OnChannelsChanged += HandleChanged;
        _nodes.OnNodesUpdated += HandleChanged;
    }

    public event Action? OnChanged;

    public int TotalUnread => GetConversations().Sum(c => c.UnreadCount);

    public IReadOnlyList<ChatMessage> GetMessages(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Filter(_router.Messages, key).ToList();
    }

    /// <summary>Makes a DM thread appear in the list even before it has messages.</summary>
    public void EnsureThread(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.DirectNode is not { } n) return;
        bool added;
        lock (_gate) { added = _openedThreads.Add(n); }
        if (added) OnChanged?.Invoke();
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
        if (changed) OnChanged?.Invoke();
    }

    public IReadOnlyList<ConversationSummary> GetConversations()
    {
        var all = _router.Messages;
        var result = new List<ConversationSummary>();

        foreach (var cfg in _channels.Configs)
        {
            var key = ConversationKey.ForChannel(cfg.Name);
            result.Add(Summarize(key, cfg.Name, Filter(all, key).ToList(), canSend: true));
        }

        var nodes = new HashSet<uint>();
        lock (_gate) { nodes.UnionWith(_openedThreads); }
        foreach (var m in all.Where(m => m.IsDirect))
        {
            var peer = m.IsOutgoing ? m.To : m.From;
            nodes.Add(peer);
        }

        var dms = nodes.Select(n =>
        {
            var key = ConversationKey.ForDirect(n);
            return Summarize(key, TitleFor(n), Filter(all, key).ToList(), _nodes.GetPublicKey(n) is not null);
        }).OrderByDescending(s => s.LastMessageUtc ?? DateTime.MinValue).ThenBy(s => s.Title, StringComparer.Ordinal);

        result.AddRange(dms);
        return result;
    }

    /// <summary>
    /// Deletes a removed channel's messages and read marker. Does nothing while another configured channel still
    /// uses the name (threads are keyed by name). Returns the number of messages deleted.
    /// </summary>
    public int ForgetChannel(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (_channels.Configs.Any(c => c.Name == name)) return 0;
        var removed = _router.RemoveChannelMessages(name);
        lock (_gate) { _readMarkers.Remove(ConversationKey.ForChannel(name)); }
        OnChanged?.Invoke();
        return removed;
    }

    public string TitleFor(uint nodeNum) => _nodes.DisplayName(nodeNum);

    public string TitleFor(ConversationKey key) => key.DirectNode is { } n ? TitleFor(n) : key.Channel ?? "";

    private ConversationSummary Summarize(ConversationKey key, string title, List<ChatMessage> msgs, bool canSend)
    {
        var last = msgs.Count > 0 ? msgs[^1] : null;
        DateTime marker;
        lock (_gate) { _readMarkers.TryGetValue(key, out marker); }
        var unread = msgs.Count(m => !m.IsOutgoing && m.TimestampUtc > marker);
        var subtitle = last is null ? null : $"{(last.IsOutgoing ? "You" : _nodes.GetUser(last.From)?.LongName is { Length: > 0 } n ? n : last.FromName)}: {last.Text}";
        return new ConversationSummary(key, title, subtitle, last?.TimestampUtc, unread, canSend);
    }

    private static IEnumerable<ChatMessage> Filter(IEnumerable<ChatMessage> all, ConversationKey key)
    {
        if (key.DirectNode is { } n)
            return all.Where(m => m.IsDirect && (m.From == n || m.To == n));
        return all.Where(m => !m.IsDirect && m.Channel == key.Channel);
    }

    private void HandleChat(ChatMessage _) => OnChanged?.Invoke();

    private void HandleChanged() => OnChanged?.Invoke();

    public void Dispose()
    {
        _router.OnChatMessage -= HandleChat;
        _router.OnSendQueueChanged -= HandleChanged;
        _channels.OnChannelsChanged -= HandleChanged;
        _nodes.OnNodesUpdated -= HandleChanged;
    }
}
