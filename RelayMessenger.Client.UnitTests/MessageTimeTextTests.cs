using System.Globalization;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class MessageTimeTextTests
{
    private static readonly TimeZoneInfo Plus2 = TimeZoneInfo.CreateCustomTimeZone("p2", TimeSpan.FromHours(2), "p2", "p2");
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en-US");
    // Expected values are formatted by the same culture (ICU versions differ in the space before AM), the day and hour are the check.
    private static DateTime U(int y, int mo, int d, int h, int mi) => new(y, mo, d, h, mi, 0, DateTimeKind.Utc);

    [Fact]
    public void TheSameLocalDay_ShowsTheTimeAlone()
        => Assert.Equal(new DateTime(2026, 12, 10, 9, 5, 0).ToString("t", En), MessageTimeText.Text(U(2026, 12, 10, 7, 5), U(2026, 12, 10, 20, 0), Plus2, En));

    [Fact]
    public void BeforeLocalMidnight_ShowsDateAndTime_EvenWithin24Hours()
        => Assert.Equal(new DateTime(2026, 12, 10, 23, 58, 0).ToString("g", En), MessageTimeText.Text(U(2026, 12, 10, 21, 58), U(2026, 12, 10, 22, 2), Plus2, En));

    [Fact]
    public void TheYearBoundary_ShowsTheOldYear()
        => Assert.Equal(new DateTime(2026, 12, 31, 23, 59, 0).ToString("g", En), MessageTimeText.Text(U(2026, 12, 31, 21, 59), U(2027, 1, 1, 10, 0), Plus2, En));

    [Fact]
    public void TheZoneDecidesTheDay()
    {
        Assert.False(MessageTimeText.DifferentDays(U(2026, 12, 10, 21, 58), U(2026, 12, 10, 22, 2), TimeZoneInfo.Utc));
        Assert.True(MessageTimeText.DifferentDays(U(2026, 12, 10, 21, 58), U(2026, 12, 10, 22, 2), Plus2));
        Assert.True(MessageTimeText.DifferentDays(U(2026, 12, 31, 21, 59), U(2026, 12, 31, 22, 1), Plus2));
    }

    // UTC-3, one hour of summer time from the third Sunday of October to the third Sunday of February, switched at local
    // midnight as Brazil once did: the day itself moves at the switch.
    private static readonly TimeZoneInfo MidnightDst = TimeZoneInfo.CreateCustomTimeZone("mdst", TimeSpan.FromHours(-3), "mdst", "mdst", "mdst-s",
        [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 0, 0, 0), 10, 3, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 0, 0, 0), 2, 3, DayOfWeek.Sunday))]);

    [Theory]
    [InlineData(2026, 10, 17, 18)] // summer time starts 2026-10-18 03:00 UTC
    [InlineData(2027, 2, 20, 18)]  // and ends 2027-02-21 02:00 UTC
    public void EveryMinuteAroundAChangeOfOffset_ShowsWhatTheZoneSays_AlsoWithAnotherZoneInBetween(int y, int mo, int d, int h)
    {
        var far = U(2030, 1, 1, 0, 0);
        for (var t = U(y, mo, d, h, 0); t < U(y, mo, d, h, 0).AddHours(18); t = t.AddMinutes(1))
        {
            Assert.Equal(TimeZoneInfo.ConvertTimeFromUtc(t, MidnightDst).ToString("g", En), MessageTimeText.Text(t, far, MidnightDst, En));
            // Another zone on the same thread in between must not answer for this one.
            Assert.Equal(TimeZoneInfo.ConvertTimeFromUtc(t, Plus2).ToString("g", En), MessageTimeText.Text(t, far, Plus2, En));
            var next = t.AddMinutes(1);
            Assert.Equal(TimeZoneInfo.ConvertTimeFromUtc(t, MidnightDst).Date != TimeZoneInfo.ConvertTimeFromUtc(next, MidnightDst).Date,
                MessageTimeText.DifferentDays(t, next, MidnightDst));
        }
    }

    [Fact]
    public void TheEdgesOfTime_DoNotThrow()
    {
        Assert.False(MessageTimeText.DifferentDays(DateTime.MinValue, DateTime.MinValue, MidnightDst));
        Assert.False(MessageTimeText.DifferentDays(DateTime.MaxValue, DateTime.MaxValue, Plus2));
    }
}
