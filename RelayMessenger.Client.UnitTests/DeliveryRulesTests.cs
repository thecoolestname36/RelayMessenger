using RelayMessenger.Client.Services.Direct;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Every cell of the receiving table (docs/direct-delivery-plan.md, Client, Receiving).</summary>
public class DeliveryRulesTests
{
    private const long Now = 10_000_000_000;
    private const long Since = Now - 100_000;

    private static readonly DmState NotSeen = new(false, false, null, Standing.Approved);
    private static readonly DmState Direct = new(true, false, Since, Standing.Approved);
    private static readonly DmState OffByUser = new(true, true, Since, Standing.Approved);
    private static readonly DmState OffNotSeen = new(false, true, null, Standing.Approved);

    private static Arrival Text(ArrivalPath path, long ms, ArrivalFrom from = ArrivalFrom.Peer, bool proven = false, uint id = 7)
        => new(ArrivalKind.Text, path, ms, from, id, proven);
    private static Arrival Mode(long ms, ArrivalFrom from = ArrivalFrom.Peer) => new(ArrivalKind.Mode, ArrivalPath.Web, ms, from, 0);

    [Fact]
    public void WebText_NotSeen_IsShown_AndTheyAreNowSeen_WithNothingOwed()
    {
        var d = DeliveryRules.Decide(Text(ArrivalPath.Web, Now), NotSeen, Now);
        Assert.Equal(new DeliveryDecision(true, true, null, false), d);
    }

    [Fact]
    public void WebText_WhenDirect_IsShown_AndNobodyIsNewlySeen()
        => Assert.Equal(new DeliveryDecision(true, false, null, false), DeliveryRules.Decide(Text(ArrivalPath.Web, Now), Direct, Now));

    [Fact]
    public void WebText_WhenTheUserTurnedItOff_IsShown_AndNothingTurnsItOn()
    {
        var d = DeliveryRules.Decide(Text(ArrivalPath.Web, Now), OffByUser, Now);
        Assert.True(d.Show);
        Assert.False(d.NowSeen);
        Assert.Null(d.Owed);
    }

    [Fact]
    public void WebText_FromAnOwnDevice_IsShown_AndShowsTheirAppToo()
        => Assert.True(DeliveryRules.Decide(Text(ArrivalPath.Web, Now, ArrivalFrom.OwnDevice), NotSeen, Now).NowSeen);

    [Fact]
    public void Mode_NotSeen_MarksAndMakesThemSeen()
        => Assert.Equal(new DeliveryDecision(true, true, null, true), DeliveryRules.Decide(Mode(Now), NotSeen, Now));

    [Fact]
    public void Mode_WhenDirect_Marks()
        => Assert.Equal(new DeliveryDecision(true, false, null, true), DeliveryRules.Decide(Mode(Now), Direct, Now));

    [Fact]
    public void Mode_WhenTheUserTurnedItOff_StillMarks_AndDoesNotAnswer()
    {
        var d = DeliveryRules.Decide(Mode(Now), OffByUser, Now);
        Assert.True(d.Marks);
        Assert.Null(d.Owed);
    }

    [Fact]
    public void Mode_FromAnOwnDevice_MarksNothing_ButShowsTheirWebApp()
        => Assert.Equal(new DeliveryDecision(true, true, null, false), DeliveryRules.Decide(Mode(Now, ArrivalFrom.OwnDevice), NotSeen, Now));

    [Fact]
    public void MeshText_NotSeen_IsShownAsToday()
        => Assert.Equal(new DeliveryDecision(true, false, null, false), DeliveryRules.Decide(Text(ArrivalPath.Mesh, Now), NotSeen, Now));

    [Fact]
    public void MeshText_WhenDirect_AndNewerThanSince_IsIgnored_AndTheirAppIsToldWithItsId()
    {
        var d = DeliveryRules.Decide(Text(ArrivalPath.Mesh, Since + 1, id: 99), Direct, Now);
        Assert.False(d.Show);
        Assert.Equal(new OwedMode(99), d.Owed);
        Assert.False(d.NowSeen);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5000)]
    public void MeshText_WhenDirect_AtOrBeforeSince_IsShown_WithNothingOwed(long fromSince)
    {
        var d = DeliveryRules.Decide(Text(ArrivalPath.Mesh, Since + fromSince), Direct, Now);
        Assert.True(d.Show);
        Assert.Null(d.Owed);
    }

    [Fact]
    public void MeshText_WhenTheUserTurnedItOff_IsShown_EvenIfNewer()
    {
        var d = DeliveryRules.Decide(Text(ArrivalPath.Mesh, Since + 5000), OffByUser, Now);
        Assert.True(d.Show);
        Assert.Null(d.Owed);
    }

    [Fact]
    public void AnOwnDevicesBroadcast_WhenDirect_IsIgnored_ButNeverAnswered()
    {
        var d = DeliveryRules.Decide(Text(ArrivalPath.Mesh, Since + 1, ArrivalFrom.OwnDevice), Direct, Now);
        Assert.False(d.Show);
        Assert.Null(d.Owed);
    }

    [Fact]
    public void AnIgnoredText_OlderThanSevenDays_IsNotReported_ButNewerIs()
    {
        var direct = Direct with { SinceMs = 1 };
        var week = (long)DeliveryRules.ReportWindow.TotalMilliseconds;
        Assert.Null(DeliveryRules.Decide(Text(ArrivalPath.Mesh, Now - week - 1), direct, Now).Owed);
        Assert.NotNull(DeliveryRules.Decide(Text(ArrivalPath.Mesh, Now - week), direct, Now).Owed);
    }

    [Fact]
    public void AMeshTextThatShowsTheirWebApp_IsShown_NowSeen_AndOwesOneEmptyMode()
    {
        var d = DeliveryRules.Decide(Text(ArrivalPath.Mesh, Now, proven: true), NotSeen, Now);
        Assert.Equal(new DeliveryDecision(true, true, new OwedMode(null), false), d);
    }

    [Fact]
    public void AMeshTextThatShowsTheirWebApp_OwesNothing_WhenTheUserTurnedDirectOff()
    {
        var d = DeliveryRules.Decide(Text(ArrivalPath.Mesh, Now, proven: true), OffNotSeen, Now);
        Assert.True(d.Show);
        Assert.True(d.NowSeen);
        Assert.Null(d.Owed);
    }

    [Fact]
    public void AMeshText_FromAnOwnDevice_NeverShowsTheOtherPersonsWebApp()
        => Assert.False(DeliveryRules.Decide(Text(ArrivalPath.Mesh, Now, ArrivalFrom.OwnDevice, proven: true), NotSeen, Now).NowSeen);

    [Fact]
    public void AMeshText_AlreadySeen_OwesNoSecondEmptyMode()
    {
        var d = DeliveryRules.Decide(Text(ArrivalPath.Mesh, Since, proven: true), Direct, Now);
        Assert.Null(d.Owed);
    }

    [Theory]
    [InlineData(ArrivalPath.Web)]
    [InlineData(ArrivalPath.Mesh)]
    public void AWaitingRequest_HoldsTheText_AndAnswersNothing_AndLearnsNothing(ArrivalPath path)
    {
        var waiting = new DmState(true, false, Since, Standing.Waiting);
        var d = DeliveryRules.Decide(Text(path, Since + 1, proven: true), waiting, Now);
        Assert.Equal(new DeliveryDecision(true, false, null, false), d);
    }

    [Theory]
    [InlineData(Standing.Waiting)]
    [InlineData(Standing.Unknown)]
    public void AMode_FromAKeyWithoutAnApprovedConversation_IsDropped(Standing standing)
        => Assert.Equal(DeliveryDecision.Ignored, DeliveryRules.Decide(Mode(Now), NotSeen with { Standing = standing }, Now));
}
