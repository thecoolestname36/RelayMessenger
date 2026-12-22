using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class MentionsTests
{
    private static string? Names(uint n) => n == 0xffccee11u ? "Ann" : n == 0x12345678u ? "Bob" : null;

    [Fact]
    public void AMentionAtTheStart_IsFirst()
    {
        var p = Mentions.Parts("@!ffccee11 hi");
        Assert.Equal([new MentionPart("@!ffccee11", 0xffccee11u), new MentionPart(" hi", null)], p);
    }

    [Fact]
    public void AMentionAtTheEnd_IsLast()
    {
        var p = Mentions.Parts("hi @!ffccee11");
        Assert.Equal([new MentionPart("hi ", null), new MentionPart("@!ffccee11", 0xffccee11u)], p);
    }

    [Fact]
    public void TwoMentions_AreBothFound_InOrder()
    {
        var p = Mentions.Parts("@!ffccee11 and @!12345678!");
        Assert.Equal([new MentionPart("@!ffccee11", 0xffccee11u), new MentionPart(" and ", null),
            new MentionPart("@!12345678", 0x12345678u), new MentionPart("!", null)], p);
    }

    [Fact]
    public void AHexDigitAfterTheToken_IsNotAMention()
    {
        Assert.Equal([new MentionPart("look @!ffccee11a", null)], Mentions.Parts("look @!ffccee11a"));
        Assert.Equal("look @!ffccee11a", Mentions.Replace("look @!ffccee11a", Names));
    }

    [Fact]
    public void UpperCaseHex_IsAMention() => Assert.Equal(0xffccee11u, Mentions.Parts("@!FFCCEE11")[0].Node);

    [Fact]
    public void ATextWithNone_IsOnePlainPart_AndMayNotContain()
    {
        Assert.Equal([new MentionPart("no mention @ here !", null)], Mentions.Parts("no mention @ here !"));
        Assert.False(Mentions.MayContain("no mention @ here !"));
        Assert.False(Mentions.MayContain(null));
        Assert.True(Mentions.MayContain("x @!ffccee11"));
    }

    [Fact]
    public void Replace_PutsTheNameForAKnownNode_AndKeepsTheTokenForAnUnknownOne()
        => Assert.Equal("@Ann saw @!deadbeef and @Bob", Mentions.Replace("@!ffccee11 saw @!deadbeef and @!12345678", Names));

    [Fact]
    public void Parts_OfNothing_IsEmpty() => Assert.Empty(Mentions.Parts(""));

    // ---- A token inside a web address belongs to the address ----

    [Fact]
    public void ATokenInsideAWebAddress_IsNotAMention_SoTheLinkStaysWhole()
    {
        const string text = "see https://example.org/@!ffccee11/profile now";
        Assert.Equal([new MentionPart(text, null)], Mentions.Parts(text));
        Assert.Equal(text, Mentions.Replace(text, Names)); // the card and Copy keep the address as sent
        // What the bubble then links is the whole address.
        Assert.Contains(MessageLinks.Split(text), s => s.Href == "https://example.org/@!ffccee11/profile");
    }

    [Fact]
    public void AMentionBesideAWebAddress_IsStillAMention()
    {
        var p = Mentions.Parts("@!ffccee11 see https://example.org/@!12345678 and @!12345678");
        Assert.Equal([new MentionPart("@!ffccee11", 0xffccee11u), new MentionPart(" see https://example.org/@!12345678 and ", null),
            new MentionPart("@!12345678", 0x12345678u)], p);
        Assert.Equal("@Ann see https://example.org/@!12345678 and @Bob", Mentions.Replace("@!ffccee11 see https://example.org/@!12345678 and @!12345678", Names));
    }

    [Fact]
    public void WhatIsNoWebAddress_DoesNotHideAMention()
    {
        // "ftp://" makes no link, and neither does an address without a host: the token is an ordinary mention.
        Assert.Equal(0xffccee11u, Mentions.Parts("ftp://example.org/@!ffccee11")[1].Node);
        Assert.Equal(0xffccee11u, Mentions.Parts("https://@!ffccee11")[^1].Node);
    }

    [Fact]
    public void TheSentencesFullStopAfterAnAddress_IsOutsideIt_SoAMentionThereCounts()
    {
        var p = Mentions.Parts("https://example.org/a. @!ffccee11");
        Assert.Equal(0xffccee11u, p[^1].Node);
    }
}
