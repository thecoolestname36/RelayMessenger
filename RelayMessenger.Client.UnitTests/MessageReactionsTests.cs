using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Grouping reactions onto their messages, and what counts as one emoji (docs/reactions-plan.md).</summary>
public class MessageReactionsTests
{
    private const uint Me = 1, Sam = 2, Ana = 3;
    private static readonly DateTime T0 = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
    private static int _t;

    private static ChatMessage Text(uint from, uint id, string text = "hi")
        => new(id, from, 0xFFFFFFFF, $"n{from}", text, "LongFast", false, from == Me, T0.AddSeconds(++_t));

    private static ChatMessage React(uint from, uint on, string emoji, uint id = 0)
        => new(id == 0 ? (uint)(1000 + ++_t) : id, from, 0xFFFFFFFF, $"n{from}", emoji, "LongFast", false, from == Me, T0.AddSeconds(++_t), ReplyId: on, IsReaction: true);

    [Fact]
    public void Chips_GroupByEmoji_InTheOrderGiven_OnePerPersonAndEmoji_AndMarkOurs()
    {
        var target = Text(Sam, 10);
        var thread = new[] { target, React(Sam, 10, "👍"), React(Ana, 10, "❤️"), React(Me, 10, "👍"), React(Sam, 10, "👍"), React(Sam, 10, "❤️") };

        var chips = MessageReactions.Of(thread, Me).ChipsOf(target);

        Assert.Equal(["👍", "❤️"], chips.Select(c => c.Emoji));
        Assert.Equal([Sam, Me], chips[0].From);
        Assert.Equal([Ana, Sam], chips[1].From);
        Assert.Equal([true, false], chips.Select(c => c.Mine));
    }

    [Fact]
    public void AReactionWhoseMessageIsNotHere_IsNotDrawn_UntilItArrives()
    {
        var reaction = React(Sam, 10, "👍");
        Assert.Empty(MessageReactions.Of([reaction, Text(Ana, 11)], Me).ChipsOf(Text(Ana, 11)));

        var target = Text(Ana, 10);
        Assert.Single(MessageReactions.Of([target, reaction], Me).ChipsOf(target));
    }

    [Fact]
    public void AnIdTwoMessagesShare_NamesNeither()
    {
        // Ids are each sender's own: two senders may pick the same one, and then nothing can say which was meant.
        var one = Text(Sam, 10);
        var two = Text(Ana, 10);
        var rx = MessageReactions.Of([one, two, React(Me, 10, "👍"), Text(Me, 11) with { ReplyId = 10 }], Me);

        Assert.Empty(rx.ChipsOf(one));
        Assert.Empty(rx.ChipsOf(two));
        Assert.Null(rx.Target(10));
    }

    [Fact]
    public void IsOnOurs_IsTrueOnlyForAReactionToOurOwnMessage()
    {
        var thread = new[] { Text(Me, 10), Text(Sam, 11) };
        Assert.True(MessageReactions.IsOnOurs(thread, React(Sam, 10, "👍")));
        Assert.False(MessageReactions.IsOnOurs(thread, React(Sam, 11, "👍")));
        Assert.False(MessageReactions.IsOnOurs(thread, React(Sam, 12, "👍")));
    }

    [Fact]
    public void TheConversationCard_ShowsAndCountsOnlyAReactionOnOurs()
    {
        var ours = Text(Me, 10);
        var theirs = Text(Sam, 11, "theirs");
        var onTheirs = React(Ana, 11, "👍");
        Assert.Equal((theirs, 1), ConversationService.Count([ours, theirs, onTheirs], DateTime.MinValue));

        var onOurs = React(Ana, 10, "❤️");
        Assert.Equal((onOurs, 2), ConversationService.Count([ours, theirs, onTheirs, onOurs], DateTime.MinValue));
        Assert.Equal((onOurs, 1), ConversationService.Count([ours, theirs, onTheirs, onOurs], theirs.TimestampUtc));
        var mine = React(Me, 11, "😂"); // our own reaction is not news, and not the card's line
        Assert.Equal((onOurs, 1), ConversationService.Count([ours, theirs, onTheirs, onOurs, mine], theirs.TimestampUtc));
    }

    [Theory]
    [InlineData("👍", "👍")]
    [InlineData(" ❤️ ", "❤️")]
    [InlineData("👍🏽", "👍🏽")]           // a skin tone
    [InlineData("👨‍👩‍👧‍👦", "👨‍👩‍👧‍👦")] // a family: many code points, one emoji
    [InlineData("🇳🇿", "🇳🇿")]            // a flag
    [InlineData("1️⃣", "1️⃣")]            // a keycap
    [InlineData("😂😂", "😂")]            // the first one
    [InlineData("☺", "☺")]
    [InlineData("a", null)]
    [InlineData("1", null)]
    [InlineData("!", null)]
    [InlineData("ok 👍", null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void Normalize_TakesTheFirstEmoji_AndNothingElse(string? typed, string? expected) => Assert.Equal(expected, MessageReactions.Normalize(typed));

    [Theory]
    [InlineData("👍")]
    [InlineData("❤️")]
    [InlineData("❤")]
    [InlineData("👍🏽")]
    [InlineData("👨‍👩‍👧‍👦")]
    [InlineData("🇳🇿")]
    [InlineData("1️⃣")]
    [InlineData("#️⃣")]
    [InlineData("☺")]
    [InlineData("‼️")] // Meshtastic-Apple's tapbacks include it
    [InlineData("⁉️")]
    [InlineData("ℹ️")]
    [InlineData("〰️")]
    public void IsEmoji_TakesOneEmoji(string emoji) => Assert.True(MessageReactions.IsEmoji(emoji));

    [Theory]
    [InlineData("+")]
    [InlineData("=")]
    [InlineData("$")]
    [InlineData("^")]
    [InlineData("~")]
    [InlineData("|")]
    [InlineData("<")]
    [InlineData("`")]
    [InlineData("a")]
    [InlineData("1")]
    [InlineData("a\uFE0F")] // a letter asked to look like an emoji is still a letter
    [InlineData("👍 click evil.example")]
    [InlineData("$$$ cheap radios, call 555-0100")]
    [InlineData("😂😂")]
    [InlineData("👍 ")]
    [InlineData("")]
    public void IsEmoji_RefusesSignsTextAndMoreThanOne(string text)
        => Assert.False(MessageReactions.IsEmoji(System.Text.RegularExpressions.Regex.Unescape(text)));

    [Fact]
    public void ARedHeart_WithOrWithoutTheEmojiSelector_IsOneChip_AndOnePersonsOneReaction()
    {
        // Clients differ in whether they send U+FE0F; the Meshtastic web client groups them as one, and so do we.
        var target = Text(Sam, 10);
        var thread = new[] { target, React(Ana, 10, "❤️"), React(Me, 10, "❤"), React(Ana, 10, "❤") };

        var chip = Assert.Single(MessageReactions.Of(thread, Me).ChipsOf(target));

        Assert.Equal(("❤️", 2), (chip.Emoji, chip.Count));
        Assert.Equal([Ana, Me], chip.From);
        Assert.Equal(thread[2], chip.Ours);
    }

    [Fact]
    public void OursIn_NamesOurMessages_ButNotAnIdTwoShare()
    {
        var thread = new[] { Text(Me, 10), Text(Sam, 11), Text(Me, 12), Text(Ana, 12), React(Sam, 10, "👍") };
        Assert.Equal([10u], MessageReactions.OursIn(thread).Order());
    }

    [Fact]
    public void AReaction_IsMeshtastics_TheEmojiFlagAndAMessageNamed()
    {
        Assert.True(RelayMessenger.Client.Services.Mesh.MeshPacketCodec.IsReaction(RelayMessenger.Client.Services.Mesh.MeshPacketCodec.TextData("👍", 7, emoji: true)));
        Assert.False(RelayMessenger.Client.Services.Mesh.MeshPacketCodec.IsReaction(RelayMessenger.Client.Services.Mesh.MeshPacketCodec.TextData("👍", 0, emoji: true)));
        Assert.False(RelayMessenger.Client.Services.Mesh.MeshPacketCodec.IsReaction(RelayMessenger.Client.Services.Mesh.MeshPacketCodec.TextData("a reply", 7)));
    }

    [Fact]
    public void TheQuickRow_IsSixEmoji() => Assert.All(MessageReactions.Quick, e => Assert.True(MessageReactions.IsEmoji(e)));
}
