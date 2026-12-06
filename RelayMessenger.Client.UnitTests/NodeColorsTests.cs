using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class NodeColorsTests
{
    [Fact]
    public void Background_IsTheLow24BitsAsRgb()
    {
        var (bg, _) = NodeColors.For(0x1a2bda15);
        Assert.Equal("rgb(43,218,21)", bg);
    }

    [Theory]
    [InlineData(0x00ffffffu, "#000")] // white background → black text
    [InlineData(0x00000000u, "#fff")] // black background → white text
    [InlineData(0x0000007fu, "#fff")] // dark blue → white text
    [InlineData(0x0000ff00u, "#000")] // bright green → black text
    public void Foreground_FollowsBrightness(uint node, string expected)
        => Assert.Equal(expected, NodeColors.For(node).Foreground);

    [Fact]
    public void Style_SetsTheCssVariables()
        => Assert.Equal("--node-bg:rgb(0,0,255);--node-fg:#fff", NodeColors.Style(0x000000ff));
}
