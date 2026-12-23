using RelayMessenger.Client.Services.Direct;

namespace RelayMessenger.Client.Services;

// What the other person's device said about our direct messages, and the pins in them (docs/dm-confirmation-plan.md): one place marks
// them, for an answer from the mesh and from web/ alike. Nothing here publishes.
public sealed partial class MessageRouterService
{
    /// <summary>
    /// Confirmations whose message this device does not hold (yet): history comes newest first, so a confirmation arrives before
    /// the text it is about. The key is the one a Direct confirmation came from (empty on the mesh). Guarded by <c>_gate</c>.
    /// </summary>
    private readonly Remembered<(uint Peer, uint Id, string Key)> _earlyReceipts = new();

    /// <summary>
    /// Marks our texts and pins to <paramref name="peer"/> that have one of these ids, by <see cref="Receipts.Replaces"/>, and saves them. A web
    /// app confirms what it got either way on <c>web/</c>; an answer from the mesh is only ever about a Broadcast text. An answer also
    /// shows that the relay had the message, so one that still waits for the relay's confirmation, or was given up, no longer does.
    /// Sends nothing.
    /// </summary>
    /// <param name="key">The key a <c>web/</c> answer came from (the caller checked it against the one on record, when there is one); null on the mesh.</param>
    private void MarkReceipts(uint peer, IReadOnlyCollection<uint> ids, Receipt receipt, byte[]? key = null)
    {
        var wanted = ids.Where(id => !MarkPin(peer, id, receipt, onMesh: key is null)).ToHashSet();
        if (wanted.Count == 0) return;
        var changed = new List<(ChatMessage Message, bool Pending)>();
        lock (_gate)
        {
            foreach (var m in _messages.In(DirectId(peer)))
            {
                if (!m.IsOutgoing || !wanted.Remove(m.PacketId)) continue;
                if ((key is null && m.Mode != DeliveryMode.Broadcast) || !receipt.Replaces(m.Receipt)) continue;
                if (_unsent.Remove((m.From, m.PacketId)) | _outbound.MarkArrived(m.PacketId))
                {
                    _unsentSealed.Remove((m.From, m.PacketId));
                    _pending.Remove(m.PacketId);
                }
                var marked = m with { Receipt = receipt };
                _messages.Replace(m, marked);
                changed.Add((marked, _pending.ContainsKey(m.PacketId)));
            }
            // Only a confirmation is kept: an old refusal may be about a text that was sent again since.
            if (receipt == Receipt.Delivered) foreach (var id in wanted) _earlyReceipts.Add((peer, id, KeyText(key)));
        }
        foreach (var (m, pending) in changed) _archive?.Save(m, pending);
        if (changed.Count > 0) OnSendQueueChanged?.Invoke(); // the status line changes
    }

    /// <summary>The same for a pin of ours in the message with <paramref name="peer"/>. False when <paramref name="sendId"/> is no send of one (any more).</summary>
    private bool MarkPin(uint peer, uint sendId, Receipt receipt, bool onMesh)
    {
        if (Pins.Sent(sendId) is not var (pin, place) || place.Peer != peer) return false;
        if ((onMesh && place.Mode != DeliveryMode.Broadcast) || !receipt.Replaces(place.Receipt)) return true;
        _outbound.MarkArrived(sendId);
        PinSent(sendId); // it still waited for the relay, or was given up
        Pins.Update(pin.Id, place.Conversation, p => p.SendId == sendId ? p with { Receipt = receipt, Noticed = false } : p);
        OnSendQueueChanged?.Invoke();
        return true;
    }

    /// <summary>The message as it is to be added: marked when its confirmation came first.</summary>
    private ChatMessage WithEarlyReceipt(ChatMessage msg)
    {
        if (msg is not { IsOutgoing: true, IsMessage: true, Receipt: not Receipt.Delivered }) return msg;
        var onRecord = _nodes.GetPublicKey(msg.To);
        lock (_gate)
        {
            var confirmed = (onRecord is not null && _earlyReceipts.Contains((msg.To, msg.PacketId, KeyText(onRecord))))
                || (msg.Mode == DeliveryMode.Broadcast && _earlyReceipts.Contains((msg.To, msg.PacketId, KeyText(null))));
            return confirmed ? msg with { Receipt = Receipt.Delivered } : msg;
        }
    }

    private static string KeyText(byte[]? key) => key is null ? string.Empty : Convert.ToHexStringLower(key);
}
