using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.Approvals;

/// <summary>
/// One service for one conversation as the screens show it. <paramref name="ByMe"/>: the open request is ours, to take back.
/// <paramref name="AskedAtMs"/> and <paramref name="AskedNumber"/>: what this device asked with, while no yes has come.
/// </summary>
public sealed record ApprovalView(ApprovalState State, bool ByMe = false, long? AskedAtMs = null, int? AskedNumber = null);

/// <summary>A request of ours that is open, or was refused.</summary>
public sealed record OwnRequest(string What, ConversationKey Conversation, ApprovalView View);

/// <summary>
/// <see cref="IApprovalStates"/> over Relay Services (docs/approvals-contract.md §4): asks, fetches the status of every channel and of
/// the message conversations it is told about, and follows the hub's news. A channel goes by its Direct side, which every member has
/// and every approval of the channel names. The last answers are kept on the device, for this Services address and our key, so they
/// count while Services is down and after a reload. It is also the one place that tells the hub what to watch (a second
/// <c>Watch</c> would replace the first).
/// <para>Nothing here reaches the relay or a radio.</para>
/// </summary>
public sealed class ApprovalsClient : IApprovalStates, IDisposable
{
    /// <summary>localStorage key of the last answers.</summary>
    public const string StorageKey = "approvals";

    private readonly IRelayServicesClient _services;
    private readonly MeshIdentityService _identity;
    private readonly ChannelService _channels;
    private readonly ConversationIds _ids;
    private readonly IStorageInterop _storage;
    private readonly ILogger _logger;

    private readonly object _gate = new();
    private Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);      // by "what id"
    private readonly Dictionary<string, long> _newest = new(StringComparer.Ordinal); // per entry, the question it answers
    private readonly HashSet<string> _followed = new(StringComparer.Ordinal);      // ids to watch beside the channels'
    private readonly HashSet<string> _fetched = new(StringComparer.Ordinal);       // ids asked about on this connection
    private long _questions;
    private string? _watched;
    private byte[]? _key;          // the identity the entries belong to
    private bool _connected;
    private bool _disposed;
    private readonly List<Task> _background = [];

    /// <summary>
    /// <paramref name="State"/> is the server's (<see cref="ApprovalStates"/>), or null while it has not said.
    /// <paramref name="Holds"/>: a message's approval goes on holding while a request for another node number waits.
    /// </summary>
    internal sealed record Entry(string? State, int? Number = null, bool ByMe = false, string? PeerNode = null, bool Holds = false,
        long? AskedAtMs = null, int? AskedNumber = null);

    internal sealed record Saved(string Address, string Key, Dictionary<string, Entry> Entries);

    public ApprovalsClient(IRelayServicesClient services, MeshIdentityService identity, ChannelService channels, ConversationIds ids,
        IStorageInterop storage, ILogger<ApprovalsClient>? logger = null)
    {
        _services = services;
        _identity = identity;
        _channels = channels;
        _ids = ids;
        _storage = storage;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        if (!services.IsAvailable) return;
        _services.ApprovalChanged += OnNews;
        _services.Reconnected += OnReconnected;
        _services.OnChanged += OnServices;
        _channels.OnChannelsChanged += OnChannels;
        _identity.OnIdentityChanged += OnIdentity;
        Loaded = LoadAsync();
    }

    /// <summary>The answers kept on the device are read.</summary>
    internal Task Loaded { get; } = Task.CompletedTask;

    /// <summary>False once the server said that it has no approvals: nothing about them is shown then.</summary>
    public bool IsOffered { get; private set; } = true;

    public event Action? Changed;

    /// <summary>What is known about the history of these conversations changed, or may have: fetch their history status.</summary>
    public event Action<IReadOnlyList<string>>? HistoryChanged;

    // ---- Reading ----

    public ApprovalState Get(string what, ConversationKey conversation)
    {
        if (Read(what, conversation) is not var (id, entry)) return ApprovalState.Unknown;
        if (entry is not { State: { } state }) return ApprovalState.Unknown;
        if (what == ApprovalKinds.Broadcast && id.IsMessage && (state == ApprovalStates.Approved || entry.Holds))
        {
            // Only for the node the app would write to: the key's number, or the one that was approved with it.
            if (Covers(id, entry.PeerNode, conversation.DirectNode!.Value)) return ApprovalState.Approved;
            return state == ApprovalStates.Approved ? ApprovalState.None : ApprovalState.Pending;
        }
        return state switch
        {
            ApprovalStates.Approved => ApprovalState.Approved,
            ApprovalStates.Pending => ApprovalState.Pending,
            ApprovalStates.Denied => ApprovalState.Denied,
            _ => ApprovalState.None,
        };
    }

    public int? NumberOf(ConversationKey channel)
        => channel.Channel is not null && Read(ApprovalKinds.Broadcast, channel) is var (_, entry) && entry?.State == ApprovalStates.Approved
            ? entry.Number : null;

    public ApprovalView View(string what, ConversationKey conversation)
    {
        var state = Get(what, conversation);
        var entry = Read(what, conversation)?.Entry;
        return new ApprovalView(state, entry?.ByMe == true, entry?.AskedAtMs, entry?.AskedNumber);
    }

    /// <summary>What this device asked for and has no yes to: waiting, or refused. Oldest first.</summary>
    public IReadOnlyList<OwnRequest> OwnRequests()
    {
        KeyValuePair<string, Entry>[] entries;
        lock (_gate) entries = _entries.Where(e => e.Value.ByMe
            || (e.Value.AskedAtMs is not null && e.Value.State is ApprovalStates.Denied or ApprovalStates.Pending)).OrderBy(e => e.Value.AskedAtMs).ToArray();
        var list = new List<OwnRequest>();
        foreach (var (name, _) in entries)
        {
            var space = name.IndexOf(' ');
            var what = name[..space];
            if (KeyedConversationId.TryParse(name[(space + 1)..], out var id) && _ids.KeyOf(id) is { } key)
                list.Add(new OwnRequest(what, key, View(what, key)));
        }
        return list;
    }

    /// <summary>The message conversations whose history is approved.</summary>
    public IReadOnlyList<ConversationKey> StoredMessages()
    {
        var prefix = ApprovalKinds.History + " ";
        string[] ids;
        lock (_gate) ids = _entries.Where(e => e.Value.State == ApprovalStates.Approved && e.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(e => e.Key[prefix.Length..]).ToArray();
        return ids.Select(t => KeyedConversationId.TryParse(t, out var id) && id.IsMessage ? _ids.KeyOf(id) : null).OfType<ConversationKey>().ToArray();
    }

    // Null when the conversation has no id (or nothing is set up). A message asked about here is followed from then on.
    private (KeyedConversationId Id, Entry? Entry)? Read(string what, ConversationKey conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (!_services.IsAvailable || _ids.For(conversation) is not { } id) return null;
        if (id.IsMessage) Follow([id.ToString()]);
        lock (_gate) return (id, _entries.GetValueOrDefault(Name(what, id.ToString())));
    }

    private bool Covers(KeyedConversationId message, string? peerNode, uint node)
        => _identity.Current is { } me && message.PeerOf(me.PublicKey) is { } peer
            && (node == MeshNodeNumber.FromPublicKey(peer) || peerNode == NodeText(node));

    private static string NodeText(uint node) => $"!{node:x8}";
    private static string Name(string what, string id) => what + " " + id;

    // ---- Asking ----

    public async Task AskAsync(string what, ConversationKey conversation, int? number = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (!_services.IsAvailable) throw new InvalidOperationException(ApprovalText.NoServices);
        await _identity.GetAsync(ct).ConfigureAwait(false);
        await _channels.EnsureLoadedAsync().ConfigureAwait(false);
        // A channel's Broadcast is asked for with both sides: that is how the server learns that they are one channel.
        var channel = _channels.Find(conversation.Channel);
        var sides = what == ApprovalKinds.Broadcast && channel is not null
            ? new[] { _ids.DirectSide(channel), _ids.Channel(channel) }.OfType<KeyedConversationId>().ToArray()
            : _ids.SidesOf(conversation).ToArray();
        var proofs = sides.Select(_ids.ProofOf).OfType<ConversationProof>().ToArray();
        if (proofs.Length == 0)
            throw new InvalidOperationException(conversation.IsMessage ? NotificationText.WaitingForPublicKey : ApprovalText.NotSaved);
        string? peerNode = null;
        if (what == ApprovalKinds.Broadcast && conversation.DirectNode is { } peer && !Covers(sides[0], null, peer)) peerNode = NodeText(peer);
        var status = await PostRequestAsync(what, proofs, conversation.IsMessage ? null : number, peerNode, channel, ct).ConfigureAwait(false);

        var first = sides[0].ToString();
        var asked = status.State == ApprovalStates.Approved ? (long?)null : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Change(what, first, Ask(), e => Answered(e, status, what, sides[0].IsMessage) with { AskedAtMs = asked, AskedNumber = number });
        await FetchAsync([first], [what]).ConfigureAwait(false); // the whole truth: a message's node number
    }

    /// <summary>
    /// An admin approves a channel without being asked (plan §6), by its name and key: the key stays here and only makes the proofs.
    /// The Broadcast side is named for Broadcast, and where the server may know it (<see cref="ConversationIds.TellsBothSides"/>).
    /// </summary>
    public async Task PreApproveAsync(string channelName, string psk, IReadOnlyCollection<string> kinds, int? number, CancellationToken ct = default)
    {
        var offered = new ChannelConfig(channelName.Trim(), psk.Trim());
        if (!ChannelService.TryValidate(offered, out var error)) throw new InvalidOperationException(error);
        await _identity.GetAsync(ct).ConfigureAwait(false);
        await _channels.EnsureLoadedAsync().ConfigureAwait(false);
        var both = _channels.Match(offered) == ChannelMatch.Joined ? _ids.TellsBothSides(_channels.Find(offered.Name)!) : ConversationIds.HasOpenKey(offered);
        foreach (var what in ApprovalKinds.All.Where(kinds.Contains))
        {
            var broadcast = what == ApprovalKinds.Broadcast;
            var sides = new[] { _ids.DirectSide(offered), broadcast || both ? _ids.Channel(offered) : null };
            var proofs = sides.OfType<KeyedConversationId>().Select(s => _ids.ProofFor(offered, s)).OfType<ConversationProof>().ToArray();
            await PostRequestAsync(what, proofs, broadcast ? number : null, null, offered, ct).ConfigureAwait(false);
        }
        await RefreshAsync().ConfigureAwait(false);
    }

    // Of a channel that is named by its Direct side alone the server is told which other side it has, by its thumbprint: so nobody ties another one to it.
    private async Task<ApprovalStatus> PostRequestAsync(string what, ConversationProof[] proofs, int? number, string? peerNode, ChannelConfig? channel, CancellationToken ct)
    {
        var thumbprint = channel is not null && proofs.Length == 1 ? _ids.ThumbprintOf(channel) : null;
        var label = _identity.Current?.LongName;
        var body = new ApprovalRequestBody(what, proofs, string.IsNullOrWhiteSpace(label) ? null : Utf8Text.Cut(label, ServicesLimits.MaxLabelLength), number, peerNode, thumbprint);
        var r = await _services.SendAsync<ApprovalStatus>(HttpMethod.Post, ServicesRoutes.ApprovalRequests, body, ct).ConfigureAwait(false);
        return r.Value ?? throw Refused(r.Status, r.Code, r.Side);
    }

    private InvalidOperationException Refused(int status, string? code, string? side)
    {
        var other = side is not null && KeyedConversationId.TryParse(side, out var id) ? id.ChannelName : null;
        return new InvalidOperationException(ApprovalText.Refusal(new ServicesResult(status, code, side), other));
    }

    /// <summary>
    /// Names both sides of a channel for a service that is approved for it, so that the approval covers what radios write, too. It is no request:
    /// where nothing is approved, nothing changes. Never throws; the server's answer says why it did not.
    /// </summary>
    public async Task<ServicesResult> NameSidesAsync(string what, ConversationKey channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var proofs = _ids.SidesOf(channel).Select(_ids.ProofOf).OfType<ConversationProof>().ToArray();
        if (proofs.Length < ServicesLimits.MaxSides) return new ServicesResult(0);
        var r = await _services.SendAsync<ApprovalStatus>(HttpMethod.Post, ServicesRoutes.ApprovalSides, new ApprovalSidesBody(what, proofs)).ConfigureAwait(false);
        return new ServicesResult(r.Status, r.Code, r.Side);
    }

    /// <summary>Takes our open request back.</summary>
    public async Task WithdrawAsync(string what, ConversationKey conversation, CancellationToken ct = default)
        => await ChangeOnServerAsync(ServicesRoutes.ApprovalRequestsWithdraw, what, conversation, ct).ConfigureAwait(false);

    /// <summary>Ends a message conversation's history: either of the two people may, and what is stored is deleted.</summary>
    public Task EndHistoryAsync(ConversationKey conversation, CancellationToken ct = default)
        => ChangeOnServerAsync(ServicesRoutes.ApprovalEnd, ApprovalKinds.History, conversation, ct);

    private async Task ChangeOnServerAsync(string route, string what, ConversationKey conversation, CancellationToken ct)
    {
        if (_ids.For(conversation) is not { } id) throw new InvalidOperationException(ApprovalText.NotSaved);
        var r = await _services.SendAsync<ApprovalStatus>(HttpMethod.Post, route, new ApprovalBody(what, id.ToString()), ct).ConfigureAwait(false);
        if (r.Value is not { } status) throw Refused(r.Status, r.Code, r.Side);
        Change(what, id.ToString(), Ask(), e => Answered(e, status, what, id.IsMessage) with { AskedAtMs = null, AskedNumber = null });
    }

    // ---- An admin's answers ----
    // Each names what the admin was shown (the time of the request, or of the no that is changed), so nobody approves what they have
    // not seen: the server answers "changed" when that is no longer there.

    public Task<ServicesResult> ApproveAsync(PendingApproval request)
        => AnswerAsync(ServicesRoutes.ApprovalsAdminApprove, request.What, request.Conversations[0], request.AtMs);

    /// <summary>Changes an earlier no.</summary>
    public Task<ServicesResult> ApproveAsync(ApprovalDecision refused)
        => AnswerAsync(ServicesRoutes.ApprovalsAdminApprove, refused.What, refused.Conversations[0], refused.AtMs);

    public Task<ServicesResult> DenyAsync(PendingApproval request)
        => AnswerAsync(ServicesRoutes.ApprovalsAdminDeny, request.What, request.Conversations[0], request.AtMs);

    public Task<ServicesResult> TakeBackAsync(ApprovalDecision approval)
        => AnswerAsync(ServicesRoutes.ApprovalsAdminWithdraw, approval.What, approval.Conversations[0], null);

    /// <summary>Forgets a no, as if nobody had asked: it leaves the admins' list, and approves nothing.</summary>
    public Task<ServicesResult> ForgetAsync(ApprovalDecision refused)
        => AnswerAsync(ServicesRoutes.ApprovalsAdminForget, refused.What, refused.Conversations[0], refused.AtMs);

    private Task<ServicesResult> AnswerAsync(string route, string what, string conversation, long? atMs)
        => _services.SendAsync(HttpMethod.Post, route, new ApprovalBody(what, conversation, atMs));

    // ---- Following ----

    /// <summary>Watches these conversations too, and asks how far they are approved when they are messages.</summary>
    public void Follow(IEnumerable<string> conversations)
    {
        if (!_services.IsAvailable) return;
        var added = new List<string>();
        lock (_gate)
            foreach (var id in conversations)
                if (_followed.Add(id)) added.Add(id);
        if (added.Count == 0) return;
        Watch();
        var messages = added.Where(a => KeyedConversationId.TryParse(a, out var id) && id.IsMessage).ToArray();
        if (messages.Length > 0 && _services.IsReachable) Background(() => FetchAsync(messages, ApprovalKinds.All));
    }

    // The channels' Direct sides and what else was followed; sent when it differs (the client sends it again after a reconnect).
    private void Watch()
    {
        var proofs = ProofsOf(Known());
        var set = string.Join('\n', proofs.Select(p => p.Id));
        lock (_gate)
        {
            if (set == _watched) return;
            _watched = set;
        }
        Background(() => _services.WatchAsync(proofs));
    }

    private string[] Known()
    {
        var channels = _channels.Configs.Select(c => _ids.DirectSide(c)?.ToString()).OfType<string>().ToArray();
        lock (_gate) return channels.Concat(_followed).Distinct(StringComparer.Ordinal).ToArray();
    }

    private ConversationProof[] ProofsOf(IEnumerable<string> conversations)
        => conversations.Select(_ids.ProofOf).OfType<ConversationProof>().Take(ServicesLimits.MaxConversations).ToArray();

    /// <summary>Asks for everything again: what was missed while Services was away, or a page that was opened.</summary>
    public Task RefreshAsync()
    {
        if (!_services.IsAvailable || _disposed) return Task.CompletedTask;
        Watch();
        // Approvals are by conversation: a channel's Broadcast side says what its Direct side says, so it is not asked about.
        return FetchAsync(Known().Where(t => KeyedConversationId.TryParse(t, out var id) && id.ChannelName is null).ToArray(), ApprovalKinds.All);
    }

    private long Ask() { lock (_gate) return ++_questions; }

    private async Task FetchAsync(IReadOnlyList<string> conversations, IReadOnlyList<string> kinds)
    {
        lock (_gate) { if (kinds.Count == ApprovalKinds.All.Count) _fetched.UnionWith(conversations); }
        foreach (var part in conversations.Chunk(ServicesLimits.MaxConversations))
        {
            var proofs = ProofsOf(part);
            if (proofs.Length == 0) continue;
            foreach (var what in kinds)
            {
                var asked = Ask();
                var r = await _services.SendAsync<ApprovalStatusResponse>(HttpMethod.Post, ServicesRoutes.ApprovalStatus, new ApprovalStatusRequest(what, proofs)).ConfigureAwait(false);
                if (r.Status == 404) { SetOffered(false); return; }
                if (r.Value is not { } answer)
                {
                    lock (_gate) _fetched.ExceptWith(part);
                    return;
                }
                SetOffered(true);
                foreach (var status in answer.Statuses)
                {
                    if (!KeyedConversationId.TryParse(status.Conversation, out var id)) continue;
                    Change(what, status.Conversation, asked, e => Answered(e, status, what, id.IsMessage));
                }
            }
        }
    }

    // What a status says, over what was there. A message's approval goes on holding while a request for another number waits.
    private static Entry Answered(Entry old, ApprovalStatus status, string what, bool message)
    {
        var holds = what == ApprovalKinds.Broadcast && message && status.State == ApprovalStates.Pending
            && (old.State == ApprovalStates.Approved || old.Holds);
        var approved = status.State == ApprovalStates.Approved;
        return old with
        {
            State = status.State,
            Number = status.Number,
            ByMe = status.ByMe,
            PeerNode = holds ? status.PeerNode ?? old.PeerNode : status.PeerNode,
            Holds = holds,
            AskedAtMs = approved ? null : old.AskedAtMs,
            AskedNumber = approved ? null : old.AskedNumber,
        };
    }

    private void Change(string what, string conversation, long asked, Func<Entry, Entry> change)
    {
        var name = Name(what, conversation);
        bool changed, moved;
        lock (_gate)
        {
            if (_newest.GetValueOrDefault(name) > asked) return; // something newer was learned meanwhile
            _newest[name] = asked;
            var had = _entries.TryGetValue(name, out var old);
            var next = change(old ?? new Entry(null));
            changed = !had || next != old;
            // Approved, or no longer: what History holds may be other now. A first "not approved" tells nothing new.
            moved = (next.State == ApprovalStates.Approved) != (old?.State == ApprovalStates.Approved);
            if (changed) _entries[name] = next;
        }
        if (!changed) return;
        Background(SaveAsync);
        Raise();
        if (moved && what == ApprovalKinds.History) HistoryChanged?.Invoke([conversation]);
    }

    // ---- News ----

    private void OnNews(ApprovalNews news)
    {
        if (!KeyedConversationId.TryParse(news.Conversation, out var id)) return;
        if (id.ChannelName is not null)
        {
            // A channel's Broadcast side says what its Direct side says, and that is the one kept here. Only History joins each side by itself.
            if (news.What == ApprovalKinds.History) HistoryChanged?.Invoke([news.Conversation]);
            return;
        }
        // Nothing of a message's node number is in it, so for its Broadcast only the status tells.
        if (!(news.What == ApprovalKinds.Broadcast && id.IsMessage))
            Change(news.What, news.Conversation, Ask(), e => Answered(e, new ApprovalStatus(news.Conversation, news.State, news.Number,
                news.State == ApprovalStates.Pending && e.ByMe, e.PeerNode), news.What, id.IsMessage));
        if (news.What == ApprovalKinds.History) HistoryChanged?.Invoke([news.Conversation]); // a member joins at this status
        Background(() => FetchAsync([news.Conversation], [news.What]));
    }

    private void OnServices()
    {
        var connected = _services.State == ServicesState.Connected;
        var came = connected && !_connected;
        _connected = connected;
        if (came) Background(RefreshAsync);
    }

    private void OnReconnected() => Background(RefreshAsync);

    private void OnChannels()
    {
        Watch();
        string[] added;
        lock (_gate) added = _channels.Configs.Select(c => _ids.DirectSide(c)?.ToString()).OfType<string>().Where(c => !_fetched.Contains(c)).ToArray();
        if (added.Length > 0 && _services.IsReachable) Background(() => FetchAsync(added, ApprovalKinds.All));
        Raise(); // a removed or re-keyed channel answers otherwise
    }

    // Another key: what was told about the one before is gone.
    private void OnIdentity()
    {
        lock (_gate)
        {
            if (_identity.Current is not { } me || _key is null || me.PublicKey.AsSpan().SequenceEqual(_key)) return;
            _key = me.PublicKey;
            _entries.Clear();
            _newest.Clear();
            _followed.Clear();
            _fetched.Clear();
            _watched = null;
            _questions++;
        }
        Background(SaveAsync);
        Raise();
        Background(RefreshAsync);
    }

    private void SetOffered(bool offered)
    {
        if (IsOffered == offered) return;
        IsOffered = offered;
        Raise();
    }

    // ---- Saved ----

    private async Task LoadAsync()
    {
        try
        {
            var me = await _identity.GetAsync().ConfigureAwait(false);
            await _channels.EnsureLoadedAsync().ConfigureAwait(false);
            var json = await _storage.GetItemAsync(StorageKey).ConfigureAwait(false);
            var saved = string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<Saved>(json, AppJson.Plain);
            lock (_gate)
            {
                _key = me.PublicKey;
                if (saved is { Entries: not null } && saved.Address == _services.Address && saved.Key == Convert.ToBase64String(me.PublicKey))
                    foreach (var (name, entry) in saved.Entries)
                        _entries.TryAdd(name, entry); // an answer that came meanwhile is newer
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "The saved approvals could not be read"); }
        Raise();
        if (_services.State == ServicesState.Connected)
        {
            _connected = true;
            Background(RefreshAsync);
        }
    }

    private async Task SaveAsync()
    {
        string json;
        lock (_gate)
        {
            if (_key is null) return;
            json = JsonSerializer.Serialize(new Saved(_services.Address, Convert.ToBase64String(_key), _entries), AppJson.Plain);
        }
        await _storage.SetItemAsync(StorageKey, json).ConfigureAwait(false);
    }

    private void Raise() => Changed?.Invoke();

    private void Background(Func<Task> work)
    {
        if (_disposed) return;
        var task = GuardAsync(work);
        lock (_gate)
        {
            _background.RemoveAll(t => t.IsCompleted);
            if (!task.IsCompleted) _background.Add(task);
        }
    }

    private async Task GuardAsync(Func<Task> work)
    {
        try { await work().ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogDebug(ex, "Approval work failed"); }
    }

    /// <summary>For tests: completes once nothing is being asked or saved.</summary>
    internal async Task IdleAsync()
    {
        await Loaded.ConfigureAwait(false);
        while (true)
        {
            Task[] running;
            lock (_gate) running = _background.Where(t => !t.IsCompleted).ToArray();
            if (running.Length == 0) return;
            await Task.WhenAll(running).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _services.ApprovalChanged -= OnNews;
        _services.Reconnected -= OnReconnected;
        _services.OnChanged -= OnServices;
        _channels.OnChannelsChanged -= OnChannels;
        _identity.OnIdentityChanged -= OnIdentity;
    }
}
