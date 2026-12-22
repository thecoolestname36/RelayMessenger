using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Options;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// The two per-channel position switches (Broadcast Position, Enable Position Requests): the channel rules (A1, A1b, A4, A5, A7),
/// the rename event, and the wording every screen shares (A4b, A6, A8, B3, E13).
/// </summary>
public class PositionSwitchesTests
{
    private const string Own = "AAECAwQFBgcICQoLDA0ODw=="; // 16 bytes
    private readonly Mock<IStorageInterop> _storage = new();
    private string? _saved;

    private ChannelService New(DefaultChannelOptions? configured = null, string? stored = null)
    {
        _saved = stored;
        _storage.Setup(s => s.GetItemAsync("mesh_channels")).ReturnsAsync(() => _saved);
        _storage.Setup(s => s.SetItemAsync("mesh_channels", It.IsAny<string>())).Callback<string, string>((_, v) => _saved = v).Returns(Task.CompletedTask);
        return new ChannelService(_storage.Object, NullLogger<ChannelService>.Instance, Microsoft.Extensions.Options.Options.Create(configured ?? new DefaultChannelOptions()));
    }

    // --- channel rules ---

    [Fact]
    public async Task ABroadcastingChannel_AlwaysAnswersRequests_WhenSaved()
    {
        var c = New();
        await c.SaveAsync([new("A", Own, 13, BroadcastPosition: true, PositionRequests: false)]);

        Assert.True(c.Configs[0].BroadcastPosition);
        Assert.True(c.Configs[0].PositionRequests);
    }

    [Fact]
    public async Task OnlyTheFirstBroadcastingChannelKeepsBroadcasting_AndTheOthersKeepTheirRequests()
    {
        var c = New();
        await c.SaveAsync([new("A", Own, 13, true, true), new("B", Own, 13, true, true), new("C", Own, 13, false, true), new("D", Own, 13, false, false)]);

        Assert.Equal(0, c.BroadcastIndex);
        Assert.Equal([true, false, false, false], c.Configs.Select(x => x.BroadcastPosition));
        Assert.Equal([true, true, true, false], c.Configs.Select(x => x.PositionRequests)); // B lost broadcast, not requests
    }

    [Fact]
    public void WithBroadcast_TurnsRequestsOnThere_AndLeavesOthersRequestsAlone()
    {
        var list = new List<ChannelConfig> { new("A", Own, 13, true, true), new("B", Own, 14, false, false), new("C", Own, 15, false, true) };

        var moved = ChannelService.WithBroadcast(list, 1);

        Assert.Equal([false, true, false], moved.Select(x => x.BroadcastPosition));
        Assert.Equal([true, true, true], moved.Select(x => x.PositionRequests)); // A keeps answering (A4), B now answers (A1b)
        Assert.Equal([13, 14, 15], moved.Select(x => x.PositionPrecision)); // precision never changes
    }

    [Fact]
    public void WithBroadcast_Null_LeavesNoBroadcastChannel_AndEveryChannelKeepsItsRequests()
    {
        var list = new List<ChannelConfig> { new("A", Own, 13, true, true), new("B", Own, 14, false, true) };

        var none = ChannelService.WithBroadcast(list, null);

        Assert.All(none, c => Assert.False(c.BroadcastPosition));
        Assert.Equal([true, true], none.Select(x => x.PositionRequests));
    }

    [Fact]
    public async Task EnablingRequests_NeverStartsBroadcasting()
    {
        var c = New();
        await c.SaveAsync([new("A", Own, 13), new("B", Own, 13)]);

        await c.SaveAsync([c.Configs[0], c.Configs[1] with { PositionRequests = true }]);

        Assert.Null(c.BroadcastIndex);
        Assert.True(c.AnySharesPosition);
        Assert.True(c.Configs[1].SharesPosition);
    }

    [Fact]
    public async Task TurningBroadcastOff_LeavesNoBroadcastChannel_AndTheChannelKeepsItsRequests()
    {
        var c = New();
        await c.SaveAsync([new("A", Own, 13, true, true), new("B", Own, 13)]);

        await c.SetBroadcastAsync(null);

        Assert.Null(c.BroadcastChannel);
        Assert.True(c.Configs[0].PositionRequests);
    }

    [Fact]
    public async Task RemovingTheBroadcastChannel_LeavesNoBroadcastChannel()
    {
        var c = New();
        await c.SaveAsync([new("A", Own, 13), new("B", Own, 13, true, true), new("C", Own, 13, false, true)]);

        await c.SaveAsync([c.Configs[0], c.Configs[2]]);

        Assert.Null(c.BroadcastIndex);
        Assert.True(c.Configs[1].PositionRequests);
    }

    [Fact]
    public async Task Reordering_KeepsTheBroadcastChannelAndEveryRequestSetting()
    {
        var c = New();
        await c.SaveAsync([new("A", Own, 13, false, true), new("B", Own, 13, true, true), new("C", Own, 13)]);

        await c.SaveAsync([c.Configs[1], c.Configs[0], c.Configs[2]]);

        Assert.Equal("B", c.BroadcastChannel?.Name);
        Assert.Equal(["B", "A", "C"], c.Configs.Select(x => x.Name));
        Assert.Equal([true, true, false], c.Configs.Select(x => x.PositionRequests));
    }

    [Fact]
    public async Task ARememberedPrecision_NeverTurnsASwitchOn()
    {
        var c = New();
        await c.SaveAsync([new("A", Own, 17)]);

        Assert.False(c.Configs[0].BroadcastPosition);
        Assert.False(c.Configs[0].PositionRequests);
        Assert.Equal(0, PositionPrecision.WireBits(c.Configs[0]));
        Assert.False(c.AnySharesPosition);
    }

    [Fact]
    public async Task Precision_IsUsedByBothSwitches()
    {
        var c = New();
        await c.SaveAsync([new("A", Own, 17, false, true), new("B", Own, 14, true, true)]);

        Assert.Equal(17, PositionPrecision.WireBits(c.Configs[0]));
        Assert.Equal(14, PositionPrecision.WireBits(c.Configs[1]));
    }

    [Fact]
    public async Task SavedSwitches_SurviveAReload()
    {
        var c = New();
        await c.SaveAsync([new("A", Own, 13, false, true), new("B", Own, 13, true, true)]);

        var again = New(stored: _saved);
        await again.LoadAsync();

        Assert.Equal([false, true], again.Configs.Select(x => x.BroadcastPosition));
        Assert.Equal([true, true], again.Configs.Select(x => x.PositionRequests));
    }

    // --- rename event ---

    [Fact]
    public async Task ARenameSave_RaisesTheRenameEvent_WithOldAndNew_BeforeChannelsChanged()
    {
        var c = New();
        await c.SaveAsync([new("Old", Own, 13), new("Other", Own, 13)]);
        var order = new List<string>();
        c.OnChannelRenamed += (from, to) => order.Add($"renamed {from}>{to}");
        c.OnChannelsChanged += () => order.Add("changed");

        await c.SaveAsync([c.Configs[0] with { Name = "New" }, c.Configs[1]], ("Old", "New"));

        Assert.Equal(["renamed Old>New", "changed"], order);
    }

    [Fact]
    public async Task ASaveWithoutARename_RaisesNoRenameEvent()
    {
        var c = New();
        await c.SaveAsync([new("A", Own, 13)]);
        var raised = 0;
        c.OnChannelRenamed += (_, _) => raised++;

        await c.SaveAsync([c.Configs[0] with { PositionRequests = true }]);
        await c.SaveAsync([c.Configs[0]], ("A", "A"));

        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task AFailedRenameSave_RaisesNothing()
    {
        var c = New();
        await c.SaveAsync([new("A", Own, 13)]);
        var raised = 0;
        c.OnChannelRenamed += (_, _) => raised++;

        await Assert.ThrowsAsync<ArgumentException>(() => c.SaveAsync([new ChannelConfig("Bad/Name", Own)], ("A", "Bad/Name")));

        Assert.Equal(0, raised);
        Assert.Equal("A", c.Configs[0].Name);
    }

    // --- DefaultChannel options (A7) ---

    [Fact]
    public async Task ADefaultChannelThatBroadcasts_AlsoAnswersRequests()
    {
        var c = New(new DefaultChannelOptions { Name = "Local", Psk = Own, BroadcastPosition = true });
        await c.LoadAsync();

        Assert.True(c.Configs[0].BroadcastPosition);
        Assert.True(c.Configs[0].PositionRequests);
        Assert.Equal("Local", c.BroadcastChannel?.Name);
    }

    [Fact]
    public async Task ADefaultChannelWithRequestsOnly_AnswersButDoesNotBroadcast()
    {
        var c = New(new DefaultChannelOptions { Name = "Local", Psk = Own, PositionRequests = true, PositionPrecision = 16 });
        await c.LoadAsync();

        Assert.False(c.Configs[0].BroadcastPosition);
        Assert.True(c.Configs[0].PositionRequests);
        Assert.Equal(16, c.Configs[0].PositionPrecision);
        Assert.Null(c.BroadcastChannel);
        Assert.True(c.AnySharesPosition);
    }

    [Fact]
    public async Task ADefaultChannelWithNoSwitches_ShareNothing_EvenWithAPrecision()
    {
        var c = New(new DefaultChannelOptions { Name = "Local", Psk = Own, PositionPrecision = 18 });
        await c.LoadAsync();

        Assert.False(c.AnySharesPosition);
        Assert.Equal(18, c.Configs[0].PositionPrecision);
    }

    [Fact]
    public async Task TheBuiltInDefaultChannel_SharesNothing()
    {
        var c = New();
        await c.LoadAsync();

        Assert.False(c.AnySharesPosition);
        Assert.Null(c.BroadcastChannel);
    }

    // --- wording ---

    private static ChannelConfig Broadcasting(string name = "LongFast") => new(name, "AQ==", 13, true, true);
    private static ChannelConfig Answering(string name = "Hike") => new(name, Own, 14, false, true);
    private static ChannelConfig Silent(string name = "Quiet") => new(name, Own, 14, false, false);

    [Fact]
    public void ThePin_IsFilledForBroadcast_OutlineForRequestsOnly_AndAbsentForNeither()
    {
        Assert.Equal("bi-geo-alt-fill pos-icon on", PositionChannelText.PinClass(Broadcasting()));
        Assert.Equal("bi-geo-alt pos-icon on", PositionChannelText.PinClass(Answering()));
        Assert.Null(PositionChannelText.PinClass(Silent()));
        Assert.Equal("pos-off pos-icon", PositionChannelText.HeaderPinClass(Silent())); // the thread header shows it crossed out
        Assert.Equal(PositionChannelText.PinClass(Answering()), PositionChannelText.HeaderPinClass(Answering()));
        Assert.Null(PositionChannelText.PinTitle(Silent()));
        Assert.StartsWith("Broadcasts your position here", PositionChannelText.PinTitle(Broadcasting()));
        Assert.StartsWith("Answers position requests here", PositionChannelText.PinTitle(Answering()));
    }

    [Fact]
    public void ThePin_HasACrosshair_OnlyWhereOurExactPositionIsBroadcast()
    {
        var precise = new ChannelConfig("Hike", Own, PositionPrecision.Precise, true, true);
        Assert.Equal("pos-precise pos-icon on", PositionChannelText.PinClass(precise));
        Assert.Contains("broadcasts your precise position", PositionChannelText.SettingsLabel(precise));
        Assert.Equal("bi-geo-alt-fill pos-icon on", PositionChannelText.PinClass(precise with { Psk = "AQ==" })); // a public key caps it
        Assert.Equal("bi-geo-alt pos-icon on", PositionChannelText.PinClass(precise with { BroadcastPosition = false }));
    }

    [Fact]
    public void TheThreadHeaderLabel_SaysWhatTheChannelDoesWithYourPosition()
    {
        Assert.Equal("Channel and location settings · does not share your position here", PositionChannelText.SettingsLabel(Silent()));
        Assert.Contains("broadcasts your position", PositionChannelText.SettingsLabel(Broadcasting()));
        Assert.Contains("answers position requests", PositionChannelText.SettingsLabel(Answering()));
    }

    [Fact]
    public void TheSummaryRow_MarksEachChannelAsBroadcastingOrAnswering()
    {
        Assert.Equal("LongFast · broadcasting · approximate ±2.9 km", PositionChannelText.Row(Broadcasting()));
        Assert.Equal("Hike · answering requests · approximate ±1.5 km", PositionChannelText.Row(Answering()));
        Assert.Equal("Quiet", PositionChannelText.Row(Silent()));
        Assert.Equal("broadcasting", PositionChannelText.Role(Broadcasting()));
        Assert.Null(PositionChannelText.Role(Silent()));
    }

    [Fact]
    public void TheEditorNote_SaysTheOldChannelKeepsAnsweringRequests()
    {
        var note = PositionChannelText.SwitchNote("Hike");

        Assert.Equal("Saving moves broadcasting here from \"Hike\". \"Hike\" keeps answering requests.", note);
    }

    [Fact]
    public void ThePickerIsRetitled_AndNoSettingsTextSaysMapsShowPrimaryChannelOnly()
    {
        Assert.Equal("Broadcast position channel", PositionChannelText.PickerTitle);
        foreach (var text in new[] { PositionChannelText.PickerIntro, PositionChannelText.PickerNone, PositionChannelText.BroadcastSummary,
                     PositionChannelText.RequestsSummary, PositionChannelText.RequestsLocked, PositionChannelText.NoChannel,
                     PositionChannelText.Switched("A", "B"), PositionChannelText.Stopped(true) })
            Assert.DoesNotContain("primary-channel", text, StringComparison.OrdinalIgnoreCase); // E13: no "maps show primary-channel positions only" note
    }

    [Fact]
    public void SwitchingTheBroadcastChannel_SaysTheOldOneKeepsAnswering_AndStoppingKeepsAnswering()
    {
        Assert.Contains("\"B\" keeps answering requests", PositionChannelText.Switched("A", "B"));
        Assert.DoesNotContain("keeps answering", PositionChannelText.Switched("A", null));
        Assert.Contains("keep answering", PositionChannelText.Stopped(anyAnswering: true));
        Assert.Equal(PositionChannelText.NoChannel, PositionChannelText.Stopped(anyAnswering: false));
    }

    [Fact]
    public void ThePickerRow_NeverMentionsChangingPrecision_AndMarksAnsweringChannels()
    {
        Assert.Equal("approximate ±2.9 km", PositionChannelText.PickerRow(Broadcasting()));
        Assert.Equal("Would broadcast approximate (±1.5 km) · answers requests", PositionChannelText.PickerRow(Answering()));
        Assert.Equal("Would broadcast approximate (±1.5 km)", PositionChannelText.PickerRow(Silent()));
    }

    [Theory]
    [InlineData(false, false, true, "No channel shares your position")]
    [InlineData(false, false, false, "No channel shares your position")]
    [InlineData(true, false, false, "Not sharing")]
    [InlineData(true, false, true, "Answering requests only")]
    [InlineData(true, true, true, "Sharing every 5 min")]
    [InlineData(true, true, false, "Not sharing")]
    public void TheSettingsStatus_KeepsBroadcastingAndAnsweringApart(bool anyShares, bool broadcasts, bool sharing, string expected)
        => Assert.Equal(expected, PositionChannelText.Status(anyShares, broadcasts, sharing, "Sharing every 5 min"));
}
