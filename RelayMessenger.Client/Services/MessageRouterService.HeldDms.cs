using System.Text.Json;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

// Direct messages over the mesh that wait for the sender's public key: held (saved on this device), the key asked for, and opened
// when a NodeInfo brings it.
public sealed partial class MessageRouterService
{
    /// <summary>A DM held for its sender's key; <paramref name="Seq"/> is the holding order (oldest = lowest). <paramref name="WebKey"/>: the key the relay proved for it, when a web app sent it.</summary>
    private readonly record struct HeldDm(long Seq, uint Id, string Topic, byte[] Payload, DateTime? RelayTime, bool Replayed, byte[]? WebKey);

    /// <summary>Held DMs to us, waiting for their sender's key, per sender and oldest first (bounded by <see cref="MaxHeldForKey"/> unless streaming).</summary>
    private readonly Dictionary<uint, List<HeldDm>> _heldForKey = new();
    private int _heldCount;
    private long _heldSeq;
    private bool _streaming;
    private bool _heldDirty; // changed since they were last saved
    private const int MaxHeldForKey = 64;

    /// <summary>localStorage key of the held DMs, still encrypted (JSON).</summary>
    internal const string HeldKey = "mesh_held_dms";

    /// <summary>A held DM as saved: its topic, the raw envelope, its relay time, when its sender's node info was asked for (Unix ms) and the key the relay proved.</summary>
    internal sealed record SavedHeld(string Topic, byte[] Payload, long? RelayMs, long? AskedMs = null, byte[]? WebKey = null);

    /// <summary>
    /// Saves the held DMs when they changed. <c>HistorySync</c> calls it before each save of its holes: those have moved past
    /// a held DM, so a reload that forgot it would never get it again. Throws when the storage does.
    /// </summary>
    public async Task SaveHeldAsync()
    {
        if (_storage is null) return;
        SavedHeld[] held;
        lock (_gate)
        {
            if (!_heldDirty) return;
            _heldDirty = false;
            held = _heldForKey.SelectMany(e => e.Value.Select(h => (e.Key, Held: h))).OrderBy(h => h.Held.Seq)
                .Select(h => new SavedHeld(h.Held.Topic, h.Held.Payload, RelayMsOf(h.Held.RelayTime), _askedNodeInfo.TryGetValue(h.Key, out var asked) ? RelayMsOf(asked) : null, h.Held.WebKey)).ToArray();
        }
        try { await _storage.SetItemAsync(HeldKey, JsonSerializer.Serialize(held, AppJson.Plain)).ConfigureAwait(false); }
        catch { lock (_gate) { _heldDirty = true; } throw; }
    }

    /// <summary>
    /// Takes up the DMs held when the page closed, as history (nothing in them is answered). One whose key arrived since is
    /// shown; the others wait on.
    /// </summary>
    private async Task RestoreHeldAsync()
    {
        if (_storage is null) return;
        SavedHeld[]? saved = null;
        try { if (await _storage.GetItemAsync(HeldKey).ConfigureAwait(false) is { Length: > 0 } json) saved = JsonSerializer.Deserialize<SavedHeld[]>(json, AppJson.Plain); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "The saved held messages could not be read"); }
        if (saved is not { Length: > 0 }) return;
        lock (_gate) { _streaming = true; } // no cap until the history sync says whether more is to come
        foreach (var h in saved)
        {
            if (h is not { Topic: not null, Payload: not null }) continue;
            if (h.AskedMs is { } asked && MeshEnvelope.TryReadHeader(h.Topic, h.Payload, out var header))
                lock (_gate) { _askedNodeInfo[header.From] = DateTimeOffset.FromUnixTimeMilliseconds(asked).UtcDateTime; }
            try { await HandleRawAsync(h.Topic, h.Payload, h.RelayMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null, replayed: true, h.WebKey).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "A saved held message could not be handled"); }
        }
        lock (_gate) { _heldDirty = true; }
    }

    /// <summary>
    /// Tells the router history is still to come (a stream runs, or was interrupted). While it is, DMs held for a sender's key are never dropped (newest
    /// first, a DM usually arrives before its sender's older NodeInfo); when all has arrived, the cap of
    /// <see cref="MaxHeldForKey"/> applies again and the oldest held DMs beyond it are dropped.
    /// </summary>
    public void SetStreaming(bool streaming)
    {
        lock (_gate)
        {
            _streaming = streaming;
            if (!streaming) while (_heldCount > MaxHeldForKey) DropOldestHeldLocked();
        }
        // History comes newest first, so a real conversation looks like a request until our own older text arrives.
        if (!streaming)
        {
            EnforceRequestCaps(null);
            ReleaseHeldReactions(null); // a key may have come by other means meanwhile (a NodeInfo)
        }
    }

    /// <summary>Drops the oldest held DM (lowest holding number). Call under <c>_gate</c>.</summary>
    private void DropOldestHeldLocked()
    {
        uint oldestFrom = 0;
        var oldest = long.MaxValue;
        foreach (var (from, list) in _heldForKey)
            if (list[0].Seq < oldest) { oldest = list[0].Seq; oldestFrom = from; }
        var l = _heldForKey[oldestFrom];
        l.RemoveAt(0);
        if (l.Count == 0) _heldForKey.Remove(oldestFrom);
        _heldCount--;
        _heldDirty = true;
    }

    /// <inheritdoc />
    public bool IsWaitingForNodeInfo(uint peerNode)
    {
        lock (_gate) { return _heldForKey.ContainsKey(peerNode); }
    }

    /// <inheritdoc />
    public event Action? Changed;

    /// <summary>Asks everyone whose messages wait for their key.</summary>
    private void AskForWaitingKeys()
    {
        (uint From, byte[]? WebKey)[] waiting;
        lock (_gate) { waiting = _heldForKey.Select(h => (h.Key, WebKeyOf(h.Value))).ToArray(); }
        foreach (var (from, webKey) in waiting) _ = AskNodeInfoAsync(from, webKey);
    }

    private void OnMqttConnection(bool connected) { if (connected) OnApprovalsChanged(); } // this relay may ask for approvals, or not

    /// <summary>The conversation is gone: what waited in it goes too.</summary>
    private void DropHeld(uint? only)
    {
        var dropped = false;
        lock (_gate)
        {
            foreach (var from in only is { } one ? [one] : _heldForKey.Keys.ToArray())
            {
                if (!_heldForKey.Remove(from, out var list)) continue;
                _heldCount -= list.Count;
                dropped = _heldDirty = true;
            }
        }
        if (dropped) Changed?.Invoke();
    }

    private static byte[]? WebKeyOf(List<HeldDm> held) => held.Find(h => h.WebKey is not null).WebKey;

    private void HoldForKey(uint from, HeldDm dm)
    {
        var added = false;
        byte[]? webKey;
        lock (_gate)
        {
            _seen.Remove((from, dm.Id)); // not handled yet: its retry must not count as a duplicate
            if (!_heldForKey.TryGetValue(from, out var list)) _heldForKey[from] = list = new List<HeldDm>();
            if (list.Exists(h => h.Id == dm.Id)) return; // another gateway's copy, or one the stream brought again
            list.Add(dm with { Seq = _heldSeq++ });
            webKey = WebKeyOf(list);
            _heldCount++;
            _heldDirty = true;
            added = true;
            if (!_streaming) while (_heldCount > MaxHeldForKey) DropOldestHeldLocked();
        }
        if (!added) return;
        Changed?.Invoke();
        _ = AskNodeInfoAsync(from, webKey); // the thread says "Waiting for their node info"; the answer arrives live
    }

    /// <summary>Decodes the DMs held for <paramref name="from"/> now that its key is known.</summary>
    private async Task RetryHeldForKeyAsync(uint from)
    {
        List<HeldDm> ready;
        lock (_gate)
        {
            if (!_heldForKey.Remove(from, out var list)) return;
            ready = list;
            _heldCount -= ready.Count;
            _heldDirty = true;
        }
        Changed?.Invoke();
        foreach (var h in ready) await HandleRawAsync(h.Topic, h.Payload, h.RelayTime, h.Replayed, h.WebKey).ConfigureAwait(false);
    }
}
