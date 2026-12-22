using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class ThreadGroupsTests
{
    private static readonly DateTime T0 = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private static ChatMessage Msg(uint from, double minutes, bool outgoing = false)
        => new(1, from, 0xffffffff, "n", "t", "LongFast", false, outgoing, T0.AddMinutes(minutes));

    [Fact]
    public void TheOldestShown_StartsAGroup() => Assert.False(ThreadGroups.Continues(null, Msg(1, 0)));

    [Theory]
    [InlineData(1u, 10, true)]   // the same sender, ten minutes at most
    [InlineData(1u, 10.1, false)]
    [InlineData(1u, -1, true)]   // clocks may disagree a little
    [InlineData(2u, 1, false)]
    public void ContinuesOnlyTheSameSender_WithinTheWindow(uint from, double minutes, bool expected)
        => Assert.Equal(expected, ThreadGroups.Continues(Msg(1, 0), Msg(from, minutes)));

    private static readonly TimeZoneInfo Plus2 = TimeZoneInfo.CreateCustomTimeZone("p2", TimeSpan.FromHours(2), "p2", "p2");

    [Fact]
    public void ANewLocalDay_EndsAGroup_EvenWithinTheWindow()
    {
        // 21:58 and 22:02 UTC are 23:58 and 00:02 at +2.
        var a = new ChatMessage(1, 1, 0xffffffff, "n", "t", "LongFast", false, false, new DateTime(2026, 12, 10, 21, 58, 0, DateTimeKind.Utc));
        var b = new ChatMessage(1, 1, 0xffffffff, "n", "t", "LongFast", false, false, new DateTime(2026, 12, 10, 22, 2, 0, DateTimeKind.Utc));
        Assert.False(ThreadGroups.Continues(a, b, Plus2));
        Assert.True(ThreadGroups.Continues(a, b, TimeZoneInfo.Utc));
    }
}
