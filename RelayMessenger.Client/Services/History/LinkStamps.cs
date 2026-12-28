using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.History;

/// <summary>
/// The stamps of the links a channel was opened with on this device (<see cref="HistoryStamp"/>, docs/history-link-plan.md), as
/// <see cref="ChannelConfig.LinkStamps"/> keeps them: one text, a space between two. Whether a stamp is good only the server knows, so none is dropped
/// before it has answered: two links may have been opened while it was away.
/// </summary>
internal static class LinkStamps
{
    /// <summary>Most that wait for the server's answer; over it the one goes that gives least.</summary>
    internal const int Max = 4;

    /// <summary>The stamps, earliest first. What is none, or no link's, is passed over.</summary>
    public static IReadOnlyList<HistoryStamp> Read(string? saved)
        => [.. (saved ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal)
            .Select(t => HistoryStamp.TryParse(t, out var stamp) && stamp.ForAnyone ? stamp : null).OfType<HistoryStamp>().OrderBy(s => s.AfterMs)];

    /// <summary>With the stamps of another link.</summary>
    public static string? With(string? saved, string? link) => Text(Read($"{saved} {link}").Take(Max));

    /// <summary>
    /// What is left once the server has given our own stamp for the channel. A link that begins before it was refused, or our own would begin there.
    /// The earliest of the others stays: our own is good for this private key alone, and whoever installed the app anew may open the link first and
    /// paste their key after it.
    /// </summary>
    public static string? After(string? saved, HistoryStamp own) => Text(Read(saved).Where(s => s.AfterMs >= own.AfterMs).Take(1));

    /// <summary>One of them begins before our own, or we have none: the server is to be asked.</summary>
    public static bool Wait(string? saved, HistoryStamp? own) => Read(saved) is [var first, ..] && (own is null || first.AfterMs < own.AfterMs);

    private static string? Text(IEnumerable<HistoryStamp> stamps) => string.Join(' ', stamps.Select(s => s.Text)) is { Length: > 0 } text ? text : null;
}
