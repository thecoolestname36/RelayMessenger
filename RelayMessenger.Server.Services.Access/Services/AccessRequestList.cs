using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Services;

/// <summary>
/// The admin's inbox of access requests, in memory only (a restart empties it; users ask again). Rules: one request per
/// identity (a new one replaces it), at most <c>max</c> waiting (then <see cref="Submit"/> says full), and a denied request
/// is remembered per identity, so the requester sees "denied", until the host restarts or that identity asks again.
/// Thread-safe (ported from the relay's <c>AccessRequests</c>).
/// </summary>
internal sealed class AccessRequestList(int max)
{
    private readonly int _max = max < 1 ? ServicesLimits.MaxAccessRequests : max;
    private readonly object _gate = new();
    private readonly Dictionary<string, PendingRequest> _pending = [];
    private readonly Dictionary<string, PendingRequest> _denied = [];

    public int Count { get { lock (_gate) return _pending.Count; } }

    /// <summary>The label as shown to the admin: control characters removed, trimmed, at most <see cref="ServicesLimits.MaxLabelLength"/> characters.</summary>
    public static string CleanLabel(string? label)
    {
        if (string.IsNullOrEmpty(label)) return "";
        var text = new string(label.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return text.Length > ServicesLimits.MaxLabelLength ? text[..ServicesLimits.MaxLabelLength].TrimEnd() : text;
    }

    /// <summary>Files (or replaces) this identity's request. False when the list is full and this identity has no request to replace.</summary>
    public bool Submit(PendingRequest request)
    {
        lock (_gate)
        {
            if (!_pending.ContainsKey(request.Key) && _pending.Count >= _max) return false;
            _denied.Remove(request.Key);
            _pending[request.Key] = request;
            return true;
        }
    }

    public PendingRequest? Pending(string key)
    {
        lock (_gate) return _pending.GetValueOrDefault(key);
    }

    /// <summary>All pending requests, oldest first.</summary>
    public IReadOnlyList<PendingRequest> List()
    {
        lock (_gate) return _pending.Values.OrderBy(r => r.AtMs).ToArray();
    }

    /// <summary>The key's request as it sees it: pending, denied or null.</summary>
    public AccessRequestState? StateOf(string key)
    {
        lock (_gate)
        {
            if (_pending.TryGetValue(key, out var p)) return new AccessRequestState(AccessRequestStates.Pending, p.Module, p.Subject);
            if (_denied.TryGetValue(key, out var d)) return new AccessRequestState(AccessRequestStates.Denied, d.Module, d.Subject);
            return null;
        }
    }

    /// <summary>Removes and returns the pending request (approval).</summary>
    public PendingRequest? Take(string key)
    {
        lock (_gate) return _pending.Remove(key, out var taken) ? taken : null;
    }

    /// <summary>Moves the pending request to denied and returns it; null when there is none.</summary>
    public PendingRequest? Deny(string key)
    {
        lock (_gate)
        {
            if (!_pending.Remove(key, out var request)) return null;
            _denied[key] = request;
            return request;
        }
    }

    /// <summary>Drops one identity's pending request and remembered denial (it became approved or was revoked). True when a pending request went.</summary>
    public bool Forget(string key)
    {
        lock (_gate)
        {
            _denied.Remove(key);
            return _pending.Remove(key);
        }
    }

    /// <summary>Drops every pending request (denials stay); returns whose they were.</summary>
    public IReadOnlyList<string> ClearPending()
    {
        lock (_gate)
        {
            string[] keys = [.. _pending.Keys];
            _pending.Clear();
            return keys;
        }
    }
}
