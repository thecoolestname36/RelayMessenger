using System.Globalization;
using System.Text;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>
/// One emoji under a message: who gave it, in the order they did, and whether we are one of them (<paramref name="Ours"/>: our
/// reaction itself, so the view can tell whether it went out).
/// </summary>
public sealed record ReactionChip(string Emoji, IReadOnlyList<uint> From, ChatMessage? Ours)
{
    public int Count => From.Count;
    public bool Mine => Ours is not null;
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
    /// and only when that is an emoji (<see cref="IsEmoji"/>), not a letter, digit or sign. Null when there is none.
    /// </summary>
    public static string? Normalize(string? typed)
    {
        var text = typed?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        var first = StringInfo.GetNextTextElement(text);
        return IsEmoji(first) ? first : null;
    }

    /// <summary>
    /// One emoji as a reaction carries it: within <see cref="WebMessage.MaxReactionBytes"/>, exactly one character as the eye sees
    /// it, and an emoji: a symbol (👍, ☺, a flag, a skin tone or a family joined to it), a keycap (1️⃣), or a character asked
    /// to look like one (‼️ ⁉️ ℹ️ 〰️: the emoji selector U+FE0F, not on a plain letter). Signs that are not emoji (+ = $ ^ ~ |) are not.
    /// </summary>
    public static bool IsEmoji(string? s)
    {
        if (string.IsNullOrEmpty(s) || Encoding.UTF8.GetByteCount(s) > WebMessage.MaxReactionBytes) return false;
        if (StringInfo.GetNextTextElementLength(s) != s.Length) return false; // exactly one text element
        if (Rune.DecodeFromUtf16(s, out var first, out _) != System.Buffers.OperationStatus.Done) return false;
        if (s.Contains(Keycap)) return true;
        if (s.Contains(EmojiSelector) && !first.IsAscii) return true;
        return Rune.GetUnicodeCategory(first) == UnicodeCategory.OtherSymbol;
    }

    /// <summary>
    /// What makes two reactions the same emoji: its text without the emoji selector, as the Meshtastic web client groups them, so "❤"
    /// and "❤️" are one chip and one person's one reaction.
    /// </summary>
    public static string KeyOf(string emoji) => emoji.Replace(EmojiSelector, string.Empty, StringComparison.Ordinal);

    private const string EmojiSelector = "️";
    private const char Keycap = '⃣';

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

        var given = new Dictionary<(uint From, uint Id), List<Gathered>>();
        var seen = new HashSet<(uint Target, uint From, string Emoji)>();
        foreach (var r in thread)
        {
            if (!r.IsReaction || !byId.TryGetValue(r.ReplyId, out var target)) continue;
            var emojiKey = KeyOf(r.Text);
            if (!seen.Add((r.ReplyId, r.From, emojiKey))) continue; // one per person and emoji
            var key = (target.From, target.PacketId);
            if (!given.TryGetValue(key, out var chips)) given[key] = chips = new();
            var chip = chips.Find(c => c.Key == emojiKey);
            if (chip is null) chips.Add(chip = new Gathered(r.Text, emojiKey)); // drawn as it first came
            chip.From.Add(r.From);
            if (r.From == me) chip.Ours = r;
        }
        var result = given.ToDictionary(p => p.Key,
            p => (IReadOnlyList<ReactionChip>)p.Value.Select(c => new ReactionChip(c.Emoji, c.From, c.Ours)).ToList());
        return new ThreadReactions(result, byId);
    }

    private sealed class Gathered(string emoji, string key)
    {
        public string Emoji { get; } = emoji;
        public string Key { get; } = key;
        public List<uint> From { get; } = new();
        public ChatMessage? Ours { get; set; }
    }

    /// <summary>Whether reaction <paramref name="r"/> in <paramref name="thread"/> is on one of our own messages (only those count as unread).</summary>
    public static bool IsOnOurs(IReadOnlyList<ChatMessage> thread, ChatMessage r) => OursIn(thread).Contains(r.ReplyId);

    /// <summary>The ids that name one of our own messages in <paramref name="thread"/>: a reaction to one of them is on ours (an id two messages share names neither).</summary>
    public static IReadOnlySet<uint> OursIn(IReadOnlyList<ChatMessage> thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        var ours = new HashSet<uint>();
        var any = new HashSet<uint>();
        var shared = new HashSet<uint>();
        foreach (var m in thread)
        {
            if (m.IsReaction) continue;
            if (!any.Add(m.PacketId)) shared.Add(m.PacketId);
            if (m.IsOutgoing) ours.Add(m.PacketId);
        }
        ours.ExceptWith(shared);
        return ours;
    }
}
