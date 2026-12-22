namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>
/// When something happened, on both of this machine's clocks, for telling the relay's time later. Neither can be trusted alone:
/// the time of day can be set, and the counter of a virtual machine can run fast for hours (seen: 8%).
/// </summary>
public readonly record struct Moment(long Timestamp, DateTimeOffset Utc)
{
    public static Moment Now(TimeProvider time) => new(time.GetTimestamp(), time.GetUtcNow());

    /// <summary>
    /// The time from this to <paramref name="later"/>: the lesser of what the two clocks say, so one that runs or was set ahead
    /// never makes it too long.
    /// </summary>
    public TimeSpan Until(Moment later, TimeProvider time)
    {
        var counted = time.GetElapsedTime(Timestamp, later.Timestamp);
        var ofDay = later.Utc - Utc;
        return counted < ofDay ? counted : ofDay;
    }
}
