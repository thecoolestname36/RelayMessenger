using RelayMessenger.Client.Services.Direct;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class MessageRequestsTests
{
    private static RequestInput None => new(false, false, false, false, false);

    [Fact]
    public void AFirstTextFromSomeoneNew_StartsARequest()
        => Assert.Equal(TextStanding.StartsRequest, MessageRequests.Classify(None));

    [Fact]
    public void MoreTextsFromTheSameSender_JoinTheRequest()
        => Assert.Equal(TextStanding.JoinsRequest, MessageRequests.Classify(None with { RequestWaiting = true }));

    [Theory]
    [InlineData("conversation")]
    [InlineData("wrote")]
    [InlineData("link")]
    [InlineData("token")]
    [InlineData("own")]
    public void NoRequest_WhenTheConversationExists_TheUserWroteFirst_TheirLinkWasOpened_TheTextCarriesTheToken_OrItIsTheUsers(string why)
    {
        var input = why switch
        {
            "conversation" => None with { ConversationExists = true },
            "wrote" => None with { UserWroteFirst = true },
            "link" => None with { LinkOpened = true },
            "token" => None with { CarriesToken = true },
            _ => None with { OwnText = true },
        };
        Assert.Equal(TextStanding.NoRequest, MessageRequests.Classify(input));
    }

    [Fact]
    public void AnOwnText_ToSomeoneWhoseRequestWaits_EndsTheWaiting()
        => Assert.Equal(TextStanding.EndsRequest, MessageRequests.Classify(None with { RequestWaiting = true, OwnText = true }));

    [Fact]
    public void ARequestKeeps_TheNewest20Texts()
    {
        var held = Enumerable.Range(0, 25).Select(i => new HeldText(5, (uint)i, 1000 + i)).Reverse().ToList(); // newest first, as history brings them
        var cut = MessageRequests.TextsToCut(held);
        Assert.Equal(5, cut.Count);
        Assert.Equal([0u, 1, 2, 3, 4], cut.Select(t => t.PacketId).Order().ToArray());
    }

    [Fact]
    public void TwentyTexts_AreNotCut()
        => Assert.Empty(MessageRequests.TextsToCut(Enumerable.Range(0, 20).Select(i => new HeldText(5, (uint)i, i)).ToList()));

    [Fact]
    public void ThePacketThatArrivedLater_IsTheNewer_WhenRelayTimesAreEqual()
    {
        var held = Enumerable.Range(0, 21).Select(i => new HeldText(5, (uint)i, 1000)).ToList();
        Assert.Equal(0u, MessageRequests.TextsToCut(held).Single().PacketId);
    }

    [Fact]
    public void The51stRequest_TakesTheOldestOnesPlace()
    {
        var waiting = Enumerable.Range(0, 51).Select(i => new WaitingRequest((uint)(100 + i), 5000 - i)).ToList(); // the last is the oldest
        Assert.Equal([150u], MessageRequests.RequestsToDrop(waiting));
    }

    [Fact]
    public void FiftyRequests_NoneGivesWay()
        => Assert.Empty(MessageRequests.RequestsToDrop(Enumerable.Range(0, 50).Select(i => new WaitingRequest((uint)i, i)).ToList()));

    [Fact]
    public void Approve_SeesThePersonFromTheEarliestDirectText()
    {
        var a = MessageRequests.Approve([new(ArrivalPath.Web, 900), new(ArrivalPath.Web, 400), new(ArrivalPath.Mesh, 100)], seenBefore: false, off: false);
        Assert.Equal(400, a.SeenFromMs);
    }

    [Fact]
    public void Approve_OwesOneEmptyMode_WhenTheDmIsDirectAndHoldsBroadcastTexts()
    {
        var a = MessageRequests.Approve([new(ArrivalPath.Web, 900), new(ArrivalPath.Mesh, 100)], seenBefore: false, off: false);
        Assert.True(a.OwesEmptyMode);
    }

    [Fact]
    public void Approve_OwesNothing_ForBroadcastTextsOfSomeoneNeverSeen()
    {
        var a = MessageRequests.Approve([new(ArrivalPath.Mesh, 100)], seenBefore: false, off: false);
        Assert.Null(a.SeenFromMs);
        Assert.False(a.OwesEmptyMode);
    }

    [Fact]
    public void Approve_OwesNothing_WhenOnlyDirectTextsAreHeld_OrWhenOff()
    {
        Assert.False(MessageRequests.Approve([new(ArrivalPath.Web, 100)], false, false).OwesEmptyMode);
        Assert.False(MessageRequests.Approve([new(ArrivalPath.Web, 100), new(ArrivalPath.Mesh, 50)], true, off: true).OwesEmptyMode);
    }
}
