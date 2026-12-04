using RelayMessenger.Shared;
using RelayMessenger.Server.Settings;

namespace RelayMessenger.Server.Access;

/// <summary>One pending request: who (key base64, the name they typed), for what, and when. The node is the key's.</summary>
public sealed record AccessRequest(string Key, string Label, ConversationId Conversation, DateTime AtUtc)
{
    public uint Node => KeyText.NodeOf(Key);
}

/// <summary>
/// The admin's inbox of access requests, in memory only (a restart empties it; users ask again). Rules
/// (docs/history-plan.md 5.6): one request per identity (a new one replaces it), at most the configured number (default <see cref="MaxPending"/>) waiting
/// (then <see cref="Submit"/> says full), and a denied request is remembered per identity, so the requester sees "not
/// approved", until the relay restarts or that identity asks again. The caller has already checked that the requester
/// proved its key. Thread-safe.
/// </summary>
public sealed class AccessRequests
{
    /// <summary>Default cap (see <see cref="HistoryOptions.MaxAccessRequests"/>).</summary>
    public const int MaxPending = HistoryOptions.DefaultMaxAccessRequests;
    public const int MaxLabelLength = 40;

    private readonly int _max;
    private readonly object _gate = new();
    private readonly Dictionary<string, AccessRequest> _pending = new();
    private readonly Dictionary<string, AccessRequest> _denied = new();

    public AccessRequests(int max = MaxPending) => _max = max < 1 ? MaxPending : max;

    /// <summary>
    /// Raised (outside the lock) with the new pending count whenever the pending list changes, so admins' screens can
    /// update live (<see cref="RelayOps.AdminChanged"/>).
    /// </summary>
    public event Action<int>? PendingChanged;

    private int PendingCount { get { lock (_gate) return _pending.Count; } }

    private void Raise(bool changed)
    {
        if (changed) PendingChanged?.Invoke(PendingCount);
    }

    /// <summary>The label as shown to the admin: control characters removed, trimmed, at most <see cref="MaxLabelLength"/> characters.</summary>
    public static string CleanLabel(string? label)
    {
        if (string.IsNullOrEmpty(label)) return "";
        var text = new string(label.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return text.Length > MaxLabelLength ? text[..MaxLabelLength].TrimEnd() : text;
    }

    /// <summary>Files (or replaces) this identity's request. False when the list is full and this identity has no request to replace.</summary>
    public bool Submit(AccessRequest request)
    {
        lock (_gate)
        {
            if (!_pending.ContainsKey(request.Key) && _pending.Count >= _max) return false;
            _denied.Remove(request.Key);
            _pending[request.Key] = request;
        }
        Raise(true);
        return true;
    }

    public AccessRequest? Pending(string key)
    {
        lock (_gate) return _pending.GetValueOrDefault(key);
    }

    /// <summary>All pending requests, oldest first.</summary>
    public IReadOnlyList<AccessRequest> List()
    {
        lock (_gate) return _pending.Values.OrderBy(r => r.AtUtc).ToArray();
    }

    /// <summary>The state this identity sees for a conversation: pending, denied or null.</summary>
    public string? StateOf(string key, ConversationId conversation)
    {
        lock (_gate)
        {
            if (_pending.TryGetValue(key, out var p) && p.Conversation == conversation) return RelayRequestStates.Pending;
            if (_denied.TryGetValue(key, out var d) && d.Conversation == conversation) return RelayRequestStates.Denied;
            return null;
        }
    }

    /// <summary>Removes and returns the pending request (approval).</summary>
    public AccessRequest? Take(string key)
    {
        AccessRequest? r;
        lock (_gate) r = _pending.Remove(key, out var taken) ? taken : null;
        Raise(r is not null);
        return r;
    }

    /// <summary>Moves the pending request to denied and returns it; null when there is none.</summary>
    public AccessRequest? Deny(string key)
    {
        AccessRequest? r;
        lock (_gate)
        {
            if (!_pending.Remove(key, out r)) return null;
            _denied[key] = r;
        }
        Raise(true);
        return r;
    }

    /// <summary>Drops one identity's pending request and remembered denial (it became approved or was revoked).</summary>
    public void Forget(string key)
    {
        bool removed;
        lock (_gate) { removed = _pending.Remove(key); _denied.Remove(key); }
        Raise(removed);
    }

    /// <summary>Drops the pending requests for one conversation (an admin kept it for everyone); returns them.</summary>
    public IReadOnlyList<AccessRequest> ClearFor(ConversationId conversation)
    {
        AccessRequest[] gone;
        lock (_gate)
        {
            gone = _pending.Values.Where(r => r.Conversation == conversation).ToArray();
            foreach (var r in gone) _pending.Remove(r.Key);
        }
        Raise(gone.Length > 0);
        return gone;
    }

    /// <summary>Drops every pending request (denials stay); returns the dropped ones.</summary>
    public IReadOnlyList<AccessRequest> ClearPending()
    {
        AccessRequest[] all;
        lock (_gate)
        {
            all = _pending.Values.ToArray();
            _pending.Clear();
        }
        Raise(all.Length > 0);
        return all;
    }
}
