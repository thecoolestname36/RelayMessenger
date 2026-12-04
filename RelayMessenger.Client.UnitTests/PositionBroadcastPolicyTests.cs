using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class PositionBroadcastPolicyTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly GeoPosition A = new(47.6000, -122.3000, null, null);
    private static readonly GeoPosition B = new(47.6010, -122.3000, null, null); // ~111 m from A
    private static readonly PositionBroadcastSettings Defaults = new();

    [Fact]
    public void DistanceMeters_OneThousandthDegreeLatitude_IsAbout111m()
        => Assert.InRange(PositionBroadcastPolicy.DistanceMeters(A, B), 110, 112);

    [Fact]
    public void Evaluate_NothingSentYet_IsInitial()
        => Assert.Equal(PositionSendReason.Initial, PositionBroadcastPolicy.Evaluate(A, null, null, T0, Defaults));

    [Theory]
    [InlineData(29, PositionSendReason.None)]   // moved enough, but inside the smart minimum interval
    [InlineData(30, PositionSendReason.Moved)]
    [InlineData(5 * 60, PositionSendReason.Interval)]
    public void Evaluate_AfterMoving(int secondsSinceSend, PositionSendReason expected)
        => Assert.Equal(expected, PositionBroadcastPolicy.Evaluate(B, A, T0, T0.AddSeconds(secondsSinceSend), Defaults));

    [Fact]
    public void Evaluate_NotMoved_OnlyOnInterval()
    {
        Assert.Equal(PositionSendReason.None, PositionBroadcastPolicy.Evaluate(A, A, T0, T0.AddMinutes(4), Defaults));
        Assert.Equal(PositionSendReason.Interval, PositionBroadcastPolicy.Evaluate(A, A, T0, T0.AddMinutes(5), Defaults));
    }

    [Fact]
    public void Evaluate_CustomDistance_IsRespected()
    {
        var far = Defaults with { SmartMinDistanceMeters = 200 };
        Assert.Equal(PositionSendReason.None, PositionBroadcastPolicy.Evaluate(B, A, T0, T0.AddMinutes(1), far));
    }

    [Fact]
    public void NextCheck_MovedButTooSoon_IsSmartDeadline_OtherwiseInterval()
    {
        Assert.Equal(T0.AddSeconds(30), PositionBroadcastPolicy.NextCheck(B, A, T0, T0.AddSeconds(5), Defaults));
        Assert.Equal(T0.AddMinutes(5), PositionBroadcastPolicy.NextCheck(A, A, T0, T0.AddSeconds(5), Defaults));
        Assert.Equal(T0.AddMinutes(5), PositionBroadcastPolicy.NextCheck(B, A, T0, T0.AddSeconds(5), Defaults with { SmartEnabled = false }));
    }

    [Fact]
    public void Normalize_ClampsAllValues()
        => Assert.Equal(new PositionBroadcastSettings(1, false, 10_000, 3600),
            new PositionBroadcastSettings(0, false, 99_999, 99_999).Normalize());
}
