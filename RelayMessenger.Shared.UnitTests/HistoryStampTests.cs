using System.Text;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Shared.UnitTests;

/// <summary>The form of a stamp (docs/history-link-plan.md), which the app reads and only the server can sign.</summary>
public sealed class HistoryStampTests
{
    private static readonly byte[] Mac = [.. Enumerable.Range(1, HistoryStamp.MacLength).Select(i => (byte)i)];

    [Theory]
    [InlineData(false, 0L, "AQAAAAAAAAABAgMEBQYHCAkKCwwNDg8Q")]
    [InlineData(true, 1_798_000_000_123L, "AgABoqEmvHsBAgMEBQYHCAkKCwwNDg8Q")]
    public void AStamp_IsReadAsItWasMade(bool forAnyone, long after, string text)
    {
        var made = HistoryStamp.Of(forAnyone, after, Mac);
        Assert.Equal(text, made.Text); // as a link has it: nothing in it to escape
        Assert.Equal(HistoryStamp.TextLength, made.Text.Length);
        Assert.Equal(made.Text, Uri.EscapeDataString(made.Text));
        Assert.True(HistoryStamp.TryParse(made.Text, out var read));
        Assert.Equal(made, read);
        Assert.Equal(Mac, read.Mac());
        Assert.Equal(HistoryStamp.Head(forAnyone, after), Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/'))[..HistoryStamp.HeadLength]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AQAAAAAAAAABAgMEBQYHCAkKCwwNDg8")]   // short
    [InlineData("AQAAAAAAAAABAgMEBQYHCAkKCwwNDg8QA")] // long
    [InlineData("AQAAAAAAAAABAgMEBQYHCAkKCwwNDg+Q")]  // not base64url
    [InlineData("AQAAAAAAAAABAgMEBQYHCAkKCwwNDg 8")]
    [InlineData("AAAAAAAAAAABAgMEBQYHCAkKCwwNDg8Q")]  // no kind there is
    [InlineData("AwAAAAAAAAABAgMEBQYHCAkKCwwNDg8Q")]
    [InlineData("3q2-78r-ur4BAgMEBQYHCAkKCwwNDg8QERITFBUWFxg")] // the key of a link before 2026-12-28
    public void WhatIsNoStamp_IsNotRead_AndNeverThrows(string? text) => Assert.False(HistoryStamp.TryParse(text, out _));

    [Fact]
    public void ATimeThatDoesNotFit_OrAnotherMac_MakesNoStamp()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => HistoryStamp.Of(false, -1, Mac));
        Assert.Throws<ArgumentOutOfRangeException>(() => HistoryStamp.Of(false, 1L << 56, Mac));
        Assert.Throws<ArgumentException>(() => HistoryStamp.Of(false, 1, Mac[..15]));
    }

    // ---- The thumbprint of a channel's Broadcast side ----

    [Fact]
    public void AThumbprint_IsOfTheNameTheHashAndTheKey()
    {
        var key = new string('a', 64);
        var side = KeyedConversationId.Channel("Hikers", 113, key);
        var print = ChannelThumbprint.Of(side);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"relaymessenger/broadcast-side/v1ch:113:{key}:Hikers"))), print);
        Assert.True(ChannelThumbprint.IsValid(print));
        foreach (var other in new[] { KeyedConversationId.Channel("Hiker", 113, key), KeyedConversationId.Channel("Hikers", 112, key), KeyedConversationId.Channel("Hikers", 113, new string('b', 64)) })
            Assert.NotEqual(print, ChannelThumbprint.Of(other));
    }

    [Fact]
    public void OnlyABroadcastSideHasOne_AndItIs64LowerCaseHex()
    {
        Assert.Throws<ArgumentException>(() => ChannelThumbprint.Of(KeyedConversationId.DirectChannel(new string('a', 64))));
        Assert.All(new[] { null, "", new string('a', 63), new string('A', 64), new string('g', 64) }, t => Assert.False(ChannelThumbprint.IsValid(t)));
    }

    [Fact]
    public void AShareSaysWhoMadeTheLink_AndNothingAboutItsStamp()
    {
        var json = ServicesJson.Serialize(new WebShare(5, "Brad", "BR"));
        Assert.Equal("{\"sentMs\":5,\"name\":\"Brad\",\"shortName\":\"BR\"}", Encoding.UTF8.GetString(json));
        Assert.Equal(new WebShare(5, "Brad", "BR"), WebMessage.ReadShare(json));
        Assert.Null(WebMessage.ReadShare("{\"sentMs\":5}"u8));
        Assert.Null(WebMessage.ReadShare("nonsense"u8));
        Assert.Null(WebMessage.ReadShare(ServicesJson.Serialize(new WebShare(5, new string('x', 40), "BR"))));
    }
}
