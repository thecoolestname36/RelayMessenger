using System.Text.RegularExpressions;
using RelayMessenger.Client.Services.Direct;

namespace RelayMessenger.Client.Services;

/// <summary>What a link in a message does when tapped.</summary>
public enum LinkKind
{
    /// <summary>Opens in a new tab.</summary>
    Web,
    /// <summary>A channel invite: offered in place, as a new tab would take the node.</summary>
    ChannelInvite,
    /// <summary>A contact link: opened in place for the same reason.</summary>
    Contact,
}

/// <summary>A run of a message's text; <see cref="Href"/> is where it leads when it is a web address, else null.</summary>
public readonly record struct TextSegment(string Text, string? Href);

/// <summary>
/// Finds the web addresses in a message. Anyone on the mesh writes these texts, so only <c>http://</c> and <c>https://</c>
/// make a link (bare domains would turn too many ordinary words into one), and the link is exactly the shown text, as
/// sent, so it cannot name one place and lead to another.
/// </summary>
public static partial class MessageLinks
{
    private const string AlwaysTrailing = ".,;:!?'";

    // \p{C} ends an address at control and formatting characters, such as the ones that reverse the reading order.
    [GeneratedRegex("""(?<![\w.@/-])https?://[^\s<>"\p{C}]+""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Address();

    /// <summary>
    /// Whether <paramref name="text"/> (an address in a message, or what was pasted into "Join link") is meant as a contact
    /// link, readable or not: it carries a <c>dm</c> value. A broken one is still one, so tapping it says why it was refused.
    /// </summary>
    public static bool IsContactLink(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return ContactLink.TryParse(text, out _, out var error) || error != ContactLinkError.NotAContactLink;
    }

    /// <summary>Where a tap on this address leads. A contact link is told first: a channel parser must not take it.</summary>
    public static LinkKind KindOf(string href)
        => IsContactLink(href) ? LinkKind.Contact : ChannelLink.TryParse(href, out _, out _) ? LinkKind.ChannelInvite : LinkKind.Web;

    /// <summary>A cheap look before <see cref="Split"/>: false means the text has no link and no mention.</summary>
    public static bool MayContain(string text)
        => text.Contains("://", StringComparison.Ordinal) || Mentions.MayContain(text);

    /// <summary><paramref name="text"/> as plain and link runs, in order; joined, they are the text again.</summary>
    public static IReadOnlyList<TextSegment> Split(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var segments = new List<TextSegment>();
        var plain = 0;
        foreach (var (start, end) in Addresses(text))
        {
            if (start > plain) segments.Add(new TextSegment(text[plain..start], null));
            segments.Add(new TextSegment(text[start..end], text[start..end]));
            plain = end;
        }
        if (plain < text.Length) segments.Add(new TextSegment(text[plain..], null));
        return segments;
    }

    /// <summary>Where the web addresses of <paramref name="text"/> lie (start, and the index after the end), in order.</summary>
    public static IReadOnlyList<(int Start, int End)> Addresses(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.Contains("://", StringComparison.Ordinal)) return [];
        var found = new List<(int, int)>();
        foreach (Match match in Address().Matches(text))
        {
            var address = TrimEnd(match.Value);
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Host.Length == 0) continue;
            found.Add((match.Index, match.Index + address.Length));
        }
        return found;
    }

    /// <summary>Leaves out the punctuation of the sentence around an address, and a closing bracket it did not open.</summary>
    private static string TrimEnd(string address)
    {
        var end = address.Length;
        while (end > 0)
        {
            var last = address[end - 1];
            var open = last switch { ')' => '(', ']' => '[', '}' => '{', _ => '\0' };
            if (AlwaysTrailing.Contains(last)) end--;
            else if (open != '\0' && Count(address, end, last) > Count(address, end, open)) end--;
            else break;
        }
        return address[..end];
    }

    private static int Count(string s, int end, char c) => s.AsSpan(0, end).Count(c);
}
