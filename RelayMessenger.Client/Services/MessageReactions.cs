using System.Globalization;
using System.Text;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>One emoji under a message: who gave it, in the order they did, and whether we are one of them.</summary>
public sealed record ReactionChip(string Emoji, IReadOnlyList<uint> From, bool Mine)
{
    public int Count => From.Count;
}

/// <summary>A thread's reactions, ready to draw: the chips per message (by its from and id) and the messages replies answer.</summary>
public sealed class ThreadReactions
{
    public static readonly ThreadReactions None = new(new Dictionary<(uint, uint), IReadOnlyList<ReactionChip>>(), new Dictionary<uint, ChatMessage>());

    private readonly IReadOnlyDictionary<(uint From, uint Id), IReadOnlyList<ReactionChip>> _chips;
    private readonly IReadOnlyDictionary<uint, ChatMessage> _targets;

    internal ThreadReactions(IReadOnlyDictionary<(uint From, uint Id), IReadOnlyList<ReactionChip>> chips, IReadOnlyDictionary<uint, ChatMessage> targets)
        => (_chips, _targets) = (chips, targets);

    /// <summary>The chips under <paramref name="m"/>, oldest emoji first; empty when nobody reacted.</summary>
    public IReadOnlyList<ReactionChip> ChipsOf(ChatMessage m) => _chips.TryGetValue((m.From, m.PacketId), out var chips) ? chips : [];

    /// <summary>The message <paramref name="replyId"/> names in this thread; null when it is not here or the id is not unique.</summary>
    public ChatMessage? Target(uint replyId) => _targets.GetValueOrDefault(replyId);
}

/// <summary>
/// Reactions as Meshtastic has them (docs/reactions-plan.md): a text with the emoji flag and the id of a message of the same
/// conversation. One per person and emoji, none can be taken back, and one whose message is not here is kept but not drawn until
/// the message arrives (Meshtastic-Android keeps them by id the same way).
/// </summary>
public static class MessageReactions
{
    /// <summary>The quick row: always these six; the + opens the phone's own emoji keyboard for any other.</summary>
    public static readonly IReadOnlyList<string> Quick = ["👍", "❤️", "😂", "😮", "😢", "🙏"];

    /// <summary>
    /// The emoji to send for what was typed: its first character as the eye sees it (one emoji, however many code points it joins),
    /// and only when that is a symbol, not a letter, digit or mark. Null when there is none.
    /// </summary>
    public static string? Normalize(string? typed)
    {
        var text = typed?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        var first = StringInfo.GetNextTextElement(text);
        return IsEmoji(first) ? first : null;
    }

    /// <summary>One emoji as a reaction carries it: within <see cref="WebMessage.MaxReactionBytes"/> and a symbol (a keycap counts).</summary>
    public static bool IsEmoji(string? s)
    {
        if (string.IsNullOrEmpty(s) || Encoding.UTF8.GetByteCount(s) > WebMessage.MaxReactionBytes) return false;
        if (s.Contains('⃣')) return true; // a keycap: 1️⃣, #️⃣
        return Rune.DecodeFromUtf16(s, out var rune, out _) == System.Buffers.OperationStatus.Done &&
               Rune.GetUnicodeCategory(rune) is UnicodeCategory.OtherSymbol or UnicodeCategory.MathSymbol or UnicodeCategory.ModifierSymbol or UnicodeCategory.CurrencySymbol;
    }

    /// <summary>
    /// The chips and reply targets of one thread (oldest first). A reaction or reply names a message by its id only, so only a
    /// message whose id is unique in the thread is its target (ids are each sender's own), as Meshtastic-Android matches them.
    /// </summary>
    public static ThreadReactions Of(IReadOnlyList<ChatMessage> thread, uint me)
    {
        ArgumentNullException.ThrowIfNull(thread);
        Dictionary<uint, ChatMessage>? byId = null;
        HashSet<uint>? shared = null;
        var any = false;
        foreach (var m in thread)
        {
            if (m.IsReaction) { any = true; continue; }
            if (m.ReplyId != 0) any = true;
            byId ??= new();
            if (!byId.TryAdd(m.PacketId, m)) (shared ??= new()).Add(m.PacketId);
        }
        if (!any || byId is null) return ThreadReactions.None;
        if (shared is not null) foreach (var id in shared) byId.Remove(id);

        var given = new Dictionary<(uint From, uint Id), List<(string Emoji, List<uint> From)>>();
        var seen = new HashSet<(uint Target, uint From, string Emoji)>();
        foreach (var r in thread)
        {
            if (!r.IsReaction || !byId.TryGetValue(r.ReplyId, out var target)) continue;
            if (!seen.Add((r.ReplyId, r.From, r.Text))) continue; // one per person and emoji
            var key = (target.From, target.PacketId);
            if (!given.TryGetValue(key, out var chips)) given[key] = chips = new();
            var i = chips.FindIndex(c => c.Emoji == r.Text);
            if (i < 0) chips.Add((r.Text, [r.From]));
            else chips[i].From.Add(r.From);
        }
        var result = given.ToDictionary(p => p.Key,
            p => (IReadOnlyList<ReactionChip>)p.Value.Select(c => new ReactionChip(c.Emoji, c.From, c.From.Contains(me))).ToList());
        return new ThreadReactions(result, byId);
    }

    /// <summary>Whether reaction <paramref name="r"/> in <paramref name="thread"/> is on one of our own messages (only those count as unread).</summary>
    public static bool IsOnOurs(IReadOnlyList<ChatMessage> thread, ChatMessage r)
    {
        ChatMessage? target = null;
        foreach (var m in thread)
        {
            if (m.IsReaction || m.PacketId != r.ReplyId) continue;
            if (target is not null) return false; // not unique: no target
            target = m;
        }
        return target is { IsOutgoing: true };
    }
}
