using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RelayMessenger.Client.Services;

/// <summary>One piece of a text: a plain run (<see cref="Node"/> null) or a node mention (<see cref="Text"/> is the token).</summary>
public readonly record struct MentionPart(string Text, uint? Node);

/// <summary>
/// Node mentions in message text, by the Meshtastic Android rule (<c>MENTION_TOKEN_REGEX</c>): <c>@</c>, <c>!</c>, exactly
/// 8 hex digits (either case), and no hex digit after, so <c>@!ffccee11a</c> is not a mention. A token inside a web address
/// (<see cref="MessageLinks.Addresses"/>) is part of that address, not a mention: the link stays whole and leads where it says.
/// </summary>
public static partial class Mentions
{
    [GeneratedRegex("@!([0-9a-fA-F]{8})(?![0-9a-fA-F])")]
    private static partial Regex Token();

    /// <summary>A cheap check that a text may hold a mention, to skip the real work per bubble (false is certain, true is "maybe").</summary>
    public static bool MayContain(string? text) => text is not null && text.Length >= 10 && text.Contains("@!", StringComparison.Ordinal);

    /// <summary>The text as plain runs and mentions, in order. No empty plain runs; a text without a mention is one plain part.</summary>
    public static IReadOnlyList<MentionPart> Parts(string? text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        if (!MayContain(text)) return [new MentionPart(text, null)];
        var parts = new List<MentionPart>();
        var addresses = MessageLinks.Addresses(text);
        var at = 0;
        foreach (Match m in Token().Matches(text))
        {
            if (InAnAddress(addresses, m.Index)) continue;
            if (m.Index > at) parts.Add(new MentionPart(text[at..m.Index], null));
            parts.Add(new MentionPart(m.Value, uint.Parse(m.Groups[1].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture)));
            at = m.Index + m.Length;
        }
        if (at < text.Length) parts.Add(new MentionPart(text[at..], null));
        return parts;
    }

    private static bool InAnAddress(IReadOnlyList<(int Start, int End)> addresses, int index)
    {
        foreach (var (start, end) in addresses) if (index >= start && index < end) return true;
        return false;
    }

    /// <summary>
    /// The text with <c>@</c> + the node's name in place of each token the lookup knows (null = unknown: the token stays), for
    /// lines that are not rendered as parts (the conversation card, a quote, Copy).
    /// </summary>
    public static string Replace(string? text, Func<uint, string?> nameOf)
    {
        ArgumentNullException.ThrowIfNull(nameOf);
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        if (!MayContain(text)) return text;
        var sb = new StringBuilder();
        foreach (var p in Parts(text))
        {
            var name = p.Node is { } n ? nameOf(n) : null;
            sb.Append(string.IsNullOrEmpty(name) ? p.Text : "@" + name);
        }
        return sb.ToString();
    }
}
