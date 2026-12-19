using System.Globalization;

namespace RelayMessenger.Client.Services;

/// <summary>
/// The time a message shows: the time alone for today, short date and time for any other day, so an old message in a thread
/// never looks like it was sent today. Days are local days; zone and culture are parameters so tests hold anywhere.
/// </summary>
public static class MessageTimeText
{
    /// <summary>The text for <paramref name="whenUtc"/> against <paramref name="nowUtc"/>: <c>t</c> on the same local day, else <c>g</c>.</summary>
    public static string Text(DateTime whenUtc, DateTime nowUtc, TimeZoneInfo? zone = null, CultureInfo? culture = null)
    {
        zone ??= TimeZoneInfo.Local;
        culture ??= CultureInfo.CurrentCulture;
        var when = Local(whenUtc, zone);
        return when.Date == Local(nowUtc, zone).Date ? when.ToString("t", culture) : when.ToString("g", culture);
    }

    /// <summary>Whether the two times fall on different local days.</summary>
    public static bool DifferentDays(DateTime aUtc, DateTime bUtc, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        return Local(aUtc, zone).Date != Local(bUtc, zone).Date;
    }

    private static DateTime Local(DateTime utc, TimeZoneInfo zone)
        => new(Math.Clamp(utc.Ticks + OffsetOf(utc, zone).Ticks, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks), DateTimeKind.Unspecified);

    // Converting to local time is slow in WebAssembly, and a thread asks for the day of every message it draws (ThreadGroups):
    // regression 26 lost about 50 ms per render to it while history streamed. An offset changes only at a transition, and
    // transitions fall on whole quarter hours of UTC (offsets are multiples of 15 minutes, switched at a local whole hour), so
    // one lookup per zone and quarter hour gives the same answer. Per thread, as the tests run in parallel; the browser has one.
    private const long QuarterTicks = 15 * TimeSpan.TicksPerMinute;
    private const int MaxCachedQuarters = 4096;
    [ThreadStatic] private static TimeZoneInfo? _cachedZone;
    [ThreadStatic] private static Dictionary<long, TimeSpan>? _offsets;

    private static TimeSpan OffsetOf(DateTime utc, TimeZoneInfo zone)
    {
        if (!ReferenceEquals(_cachedZone, zone) || _offsets is null || _offsets.Count >= MaxCachedQuarters)
        {
            _cachedZone = zone;
            _offsets = [];
        }
        var quarter = utc.Ticks / QuarterTicks;
        if (!_offsets.TryGetValue(quarter, out var offset))
            _offsets[quarter] = offset = zone.GetUtcOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
        return offset;
    }
}
