using Xunit;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.UnitTests;

public class PositionSourceTextTests
{
    [Theory]
    [InlineData("Alice Long", "ALI", "Alice Long")]
    [InlineData("", "ALI", "ALI")]
    [InlineData(null, " ", "!000000ff")]
    public void NameOf_IsLongThenShortThenId(string? l, string? s, string expected)
        => Assert.Equal(expected, PositionSourceText.NameOf(0xff, l, s));

    [Fact]
    public void TheSentence_IsExact() => Assert.Equal("Shared in your messages with Bob", PositionSourceText.SharedInDm("Bob"));

    [Fact]
    public void TargetFor_CoversOwnChannelAndDm()
    {
        Assert.Null(PositionSourceText.TargetFor(1, true, false, null));
        Assert.Equal(new MapTarget(1, null), PositionSourceText.TargetFor(1, true, true, null));
        Assert.Null(PositionSourceText.TargetFor(2, false, true, null));
        Assert.Equal(new MapTarget(2, "Alpha"), PositionSourceText.TargetFor(2, false, true, new PositionSource("Alpha")));
        Assert.Equal(new MapTarget(2, null, InDm: true), PositionSourceText.TargetFor(2, false, true, new PositionSource(null)));
    }

    [Fact]
    public void MapMarker_CarriesTheSource()
    {
        var m = MapMarker.From(new NodeStateModel { Id = 8, Latitude = 1, Longitude = 1 }, source: "Shared in your messages with Bob");
        Assert.Equal("Shared in your messages with Bob", m.Source);
        Assert.Null(m.Channel);
    }
}
