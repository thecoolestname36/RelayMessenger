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
}
