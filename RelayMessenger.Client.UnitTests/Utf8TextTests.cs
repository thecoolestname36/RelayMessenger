using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class Utf8TextTests
{
    [Theory]
    [InlineData("Campsite", 29, "Campsite")]
    [InlineData("  padded  ", 29, "padded")]
    [InlineData("abcdefghij", 4, "abcd")]
    [InlineData("ab🏕cd", 5, "ab")]     // the 4-byte emoji does not fit after "ab" in 5 bytes: never split it
    [InlineData("ab🏕cd", 6, "ab🏕")]
    [InlineData("a🏕bc", 4, "a")]       // and nothing after it takes its place
    [InlineData(null, 4, "")]
    public void Cut_KeepsWholeCharacters(string? text, int max, string expected) => Assert.Equal(expected, Utf8Text.Cut(text, max));

    [Fact]
    public void CutLine_DropsControlCharacters() => Assert.Equal("ab c", Utf8Text.CutLine("a\nb\t c\u0000", 39));
}
