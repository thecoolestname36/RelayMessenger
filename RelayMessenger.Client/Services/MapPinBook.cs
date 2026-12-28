using System.Text.Json;
using System.Text.Json.Serialization;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Direct;

namespace RelayMessenger.Client.Services;

/// <summary>What became of our latest send of a pin to one place.</summary>
public enum PinSend
{
    /// <summary>Nothing of ours went there: the pin was received there.</summary>
    None,
    /// <summary>Waiting in the outbound queue, or sent and not confirmed yet.</summary>
    Sending,
    Sent,
    /// <summary>Broadcast was refused and it went Direct: the web apps have it, radios do not.</summary>
    FellBack,
    /// <summary>The relay refused the packet.</summary>
    Failed,
    /// <summary>Nobody has it: Broadcast was refused with no web app it could go to, or nothing can be written there.</summary>
    NotSent,
    /// <summary>It went out and the relay did not answer: it may have it or not.</summary>
    Unconfirmed,
}

/// <summary>
/// One place a pin is in: a channel (<paramref name="Channel"/> with <paramref name="ChannelHash"/>, which tells it from another channel
/// of the same name) or the conversation with <paramref name="Peer"/>. <paramref name="From"/> put it there first,
/// <paramref name="AtMs"/> is when (relay time). <paramref name="SendId"/>, <paramref name="Mode"/>, <paramref name="State"/>,
/// <paramref name="Refused"/>: our latest send there. <paramref name="OnWeb"/>: the web apps have it since a refusal.
/// <paramref name="Noticed"/>: the user dismissed what the map said about it. <paramref name="Receipt"/>: what the other person's
/// device said about that send, in a message; a channel has none.
/// </summary>
public sealed record PinPlace(string? Channel, string? ChannelHash, uint? Peer, uint From, long AtMs, uint SendId = 0,
    DeliveryMode Mode = DeliveryMode.Direct, PinSend State = PinSend.None, BroadcastRefusal Refused = BroadcastRefusal.None,
    bool OnWeb = false, bool Noticed = false, Receipt Receipt = Receipt.None)
{
    [JsonIgnore]
    public ConversationKey Conversation => Peer is { } peer ? ConversationKey.ForDirect(peer) : ConversationKey.ForChannel(Channel!);

    public bool Is(ConversationKey conversation) => Peer == conversation.DirectNode && (Peer is not null || Channel == conversation.Channel);

    /// <summary>Their radio said that it could not take our send.</summary>
    [JsonIgnore]
    public bool NotReceived => Receipt.IsRefusal();

    /// <summary>Our send did not reach everybody it was meant for. The other person's device having it beats whatever the relay said.</summary>
    [JsonIgnore]
    public bool IsProblem => Receipt != Receipt.Delivered && (NotReceived || State is PinSend.FellBack or PinSend.Unconfirmed or PinSend.Failed or PinSend.NotSent);
}

/// <summary>Meshtastic's waypoint as we last sent it, for sending it again once it is gone from the map (a delete).</summary>
public sealed record PinContent(int LatitudeI, int LongitudeI, uint Expire, uint LockedTo, string Title, string Message, uint Icon);

/// <summary>A pin and where it is. <paramref name="Maker"/>: the node it was first seen from; only its sends add places.</summary>
public sealed record PinEntry(uint Id, uint Maker, IReadOnlyList<PinPlace> Places, PinContent? Content = null)
{
    public PinPlace? In(ConversationKey conversation) => Places.FirstOrDefault(p => p.Is(conversation));
}

/// <summary>
/// Where each pin on the map was sent to and received from (docs/conversation-modes-plan.md §4.8), on this device: a change or a delete
/// goes to all of those places, the map shows a pin by them, and each keeps what became of our send. The pin itself is in the node
/// database (<see cref="NodeService.GetWaypoint"/>). Saved in localStorage; nothing here throws.
/// </summary>
public sealed class MapPinBook
{
    public const string StorageKey = "map_pins";

    /// <summary>As many as the node database keeps waypoints; the ones untouched the longest go first.</summary>
    public const int MaxPins = NodeService.MaxWaypoints;

    private readonly IStorageInterop _storage;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly Dictionary<uint, PinEntry> _pins = new();
    private Task? _load;
    private uint? _focus;

    public MapPinBook(IStorageInterop storage, ILogger logger)
    {
        _storage = storage;
        _logger = logger;
    }

    /// <summary>Raised when a pin's places or what became of a send changed.</summary>
    public event Action? OnChanged;

    /// <summary>Raised when the user asked to see a pin on the map (<see cref="TakeFocus"/>).</summary>
    public event Action? OnFocusRequested;

    public void RequestFocus(uint pinId)
    {
        _focus = pinId;
        OnFocusRequested?.Invoke();
    }

    /// <summary>The pin the map was asked to show, once.</summary>
    public uint? TakeFocus()
    {
        var focus = _focus;
        _focus = null;
        return focus;
    }

    public PinEntry? Get(uint id)
    {
        lock (_gate) return _pins.GetValueOrDefault(id);
    }

    public IReadOnlyList<PinEntry> All
    {
        get { lock (_gate) return _pins.Values.ToList(); }
    }

    /// <summary>The pin and place our send <paramref name="sendId"/> went to; null when a newer send took its place.</summary>
    public (PinEntry Pin, PinPlace Place)? Sent(uint sendId)
    {
        lock (_gate)
        {
            foreach (var pin in _pins.Values)
                if (pin.Places.FirstOrDefault(p => p.State != PinSend.None && p.SendId == sendId) is { } place) return (pin, place);
            return null;
        }
    }

    /// <summary>
    /// Puts <paramref name="place"/> into the pin, replacing what was there for the same conversation. A pin not known yet is made, with
    /// the place's sender as its maker.
    /// </summary>
    public void Put(uint id, PinPlace place, PinContent? content = null) => Change(id, pin =>
    {
        pin ??= new PinEntry(id, place.From, []);
        var places = pin.Places.Where(p => !p.Is(place.Conversation)).Append(place).ToList();
        return pin with { Places = places, Content = content ?? pin.Content };
    });

    /// <summary>A pin was received in a place: noted when the place is new and the pin's maker put it there.</summary>
    public void Received(uint id, PinPlace place) => Change(id, pin =>
    {
        pin ??= new PinEntry(id, place.From, []);
        if (pin.Maker != place.From) return pin;
        var held = pin.In(place.Conversation);
        // Another channel under the same name takes the old one's place.
        if (held is not null && held.ChannelHash == place.ChannelHash) return pin;
        return pin with { Places = pin.Places.Where(p => !p.Is(place.Conversation)).Append(place).ToList() };
    });

    /// <summary>Changes one place; does nothing when the pin is not there.</summary>
    public void Update(uint id, ConversationKey conversation, Func<PinPlace, PinPlace> change) => Change(id, pin =>
        pin is null ? null : pin with { Places = pin.Places.Select(p => p.Is(conversation) ? change(p) : p).ToList() });

    /// <summary>
    /// These conversations were deleted (null: every one): no pin is there any more, and no later change of one goes there. Returns the pins
    /// that are left in no place at all.
    /// </summary>
    public async Task<IReadOnlyList<uint>> ForgetAsync(IReadOnlyCollection<uint>? peers)
    {
        await LoadAsync().ConfigureAwait(false);
        var nowhere = new List<uint>();
        var changed = false;
        lock (_gate)
        {
            foreach (var pin in _pins.Values.ToList())
            {
                var left = pin.Places.Where(p => p.Peer is not { } peer || peers?.Contains(peer) == false).ToList();
                if (left.Count == pin.Places.Count) continue;
                changed = true;
                if (left.Count > 0) { _pins[pin.Id] = pin with { Places = left }; continue; }
                _pins.Remove(pin.Id);
                nowhere.Add(pin.Id);
            }
        }
        if (!changed) return nowhere;
        _ = SaveAsync();
        OnChanged?.Invoke();
        return nowhere;
    }

    private void Change(uint id, Func<PinEntry?, PinEntry?> change)
    {
        lock (_gate)
        {
            var before = _pins.GetValueOrDefault(id);
            var after = change(before);
            if (after is null || ReferenceEquals(after, before)) return;
            _pins[id] = after;
            while (_pins.Count > MaxPins) _pins.Remove(_pins.Values.MinBy(p => p.Places.Max(x => x.AtMs))!.Id);
        }
        _ = SaveAsync();
        OnChanged?.Invoke();
    }

    /// <summary>Reads what was saved, once; later calls wait for the same read. What changed meanwhile wins over the saved copy.</summary>
    public Task LoadAsync()
    {
        lock (_gate) return _load ??= ReadAsync();
    }

    private async Task ReadAsync()
    {
        try
        {
            if (await _storage.GetItemAsync(StorageKey).ConfigureAwait(false) is not { Length: > 0 } json
                || JsonSerializer.Deserialize<List<PinEntry>>(json, AppJson.Plain) is not { } saved) return;
            lock (_gate)
            {
                foreach (var pin in saved.Where(p => p is { Id: not 0, Places.Count: > 0 }))
                {
                    // What was on its way when the page closed: the queue is gone with it, and nobody knows whether it went out.
                    var places = pin.Places.Where(p => p.Channel is not null || p.Peer is not null)
                        .Select(p => p.State == PinSend.Sending ? p with { State = p.OnWeb ? PinSend.FellBack : PinSend.Unconfirmed } : p);
                    // The saved maker stands: what arrived before the read adds only that node's places.
                    if (_pins.TryGetValue(pin.Id, out var now))
                        _pins[pin.Id] = now with
                        {
                            Maker = pin.Maker,
                            Places = places.Where(p => now.In(p.Conversation) is null).Concat(now.Places.Where(p => p.From == pin.Maker || p.State != PinSend.None)).ToList(),
                            Content = now.Content ?? pin.Content,
                        };
                    else _pins[pin.Id] = pin with { Places = places.ToList() };
                }
            }
            OnChanged?.Invoke();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "The saved places of the pins were unreadable"); }
    }

    private async Task SaveAsync()
    {
        await LoadAsync().ConfigureAwait(false); // never over what was not read yet
        string json;
        lock (_gate) json = JsonSerializer.Serialize(_pins.Values.ToList());
        try { await _storage.SetItemAsync(StorageKey, json).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Saving the places of the pins failed"); }
    }
}
