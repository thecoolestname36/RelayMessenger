using RelayMessenger.Client.Services.Direct;

namespace RelayMessenger.Client.Services;

// What the other person's device said about our direct messages (docs/dm-confirmation-plan.md): one place marks them, for an
// answer from the mesh and from web/ alike. Nothing here publishes.
public sealed partial class MessageRouterService
{
    /// <summary>
    /// Confirmations whose message this device does not hold (yet): history comes newest first, so a confirmation arrives before
    /// the text it is about. The key is the one a Direct confirmation came from (empty on the mesh). Guarded by <c>_gate</c>.
    /// </summary>
    private readonly Remembered<(uint Peer, uint Id, DeliveryMode Mode, string Key)> _earlyReceipts = new();

    /// <summary>
    /// Marks our texts to <paramref name="peer"/> that have one of these ids and went out in <paramref name="mode"/>, by
    /// <see cref="Receipts.Replaces"/>, and saves them. An answer also shows that the relay had the message, so one that still
    /// waits for the relay's confirmation, or was given up, no longer does. Sends nothing.
    /// </summary>
    /// <param name="key">The key a <c>web/</c> answer came from (the caller checked it against the one on record, when there is one); null on the mesh.</param>
    private void MarkReceipts(uint peer, IReadOnlyCollection<uint> ids, Receipt receipt, DeliveryMode mode, byte[]? key = null)
    {
        if (ids.Count == 0) return;
        var wanted = ids.ToHashSet();
        var changed = new List<(ChatMessage Message, bool Pending)>();
        lock (_gate)
        {
            if (_threads.TryGetValue($"d:{peer}", out var thread))
            {
                for (var i = 0; i < thread.Count; i++)
                {
                    if (thread[i].Message is not { IsOutgoing: true } m || !wanted.Remove(m.PacketId)) continue;
                    if (m.Mode != mode || !receipt.Replaces(m.Receipt)) continue;
                    if (_unsent.Remove((m.From, m.PacketId)) | _outbound.MarkArrived(m.PacketId))
                    {
                        _unsentSealed.Remove((m.From, m.PacketId));
                        _pendingIds.Remove(m.PacketId);
                    }
                    var marked = m with { Receipt = receipt };
                    thread[i] = thread[i] with { Message = marked };
                    changed.Add((marked, _pendingIds.Contains(m.PacketId)));
                }
                if (changed.Count > 0) StaleLocked($"d:{peer}");
            }
            // Only a confirmation is kept: an old refusal may be about a text that was sent again since.
            if (receipt == Receipt.Delivered) foreach (var id in wanted) _earlyReceipts.Add((peer, id, mode, KeyText(key)));
        }
        foreach (var (m, pending) in changed) _archive?.Save(m, pending);
        if (changed.Count > 0) OnSendQueueChanged?.Invoke(); // the status line changes
    }

    /// <summary>The message as it is to be added: marked when its confirmation came first.</summary>
    private ChatMessage WithEarlyReceipt(ChatMessage msg)
    {
        if (msg is not { IsOutgoing: true, IsDirect: true, Receipt: not Receipt.Delivered }) return msg;
        var key = KeyText(msg.Mode == DeliveryMode.Direct ? _nodes.GetPublicKey(msg.To) : null);
        lock (_gate) { return _earlyReceipts.Contains((msg.To, msg.PacketId, msg.Mode, key)) ? msg with { Receipt = Receipt.Delivered } : msg; }
    }

    private static string KeyText(byte[]? key) => key is null ? string.Empty : Convert.ToHexStringLower(key);
}
