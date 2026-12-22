using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class HistoryChoiceServiceTests
{
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly Mock<IMqttService> _mqtt = new();
    private readonly Dictionary<string, string> _store = new();
    private readonly MeshIdentityService _identity;
    private readonly ChannelService _channels;
    private static readonly ConversationKey Chan = ConversationKey.ForChannel("LongFast");
    private static readonly ConversationKey Dm = ConversationKey.ForDirect(0x1234);

    public HistoryChoiceServiceTests()
    {
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => _store.GetValueOrDefault(k));
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { _store[k] = v; return Task.CompletedTask; });
        _identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        _channels = TestChannels.WithLongFast(_storage.Object);
    }

    private async Task<HistoryChoiceService> CreateAsync()
    {
        await _identity.GetAsync();
        var service = new HistoryChoiceService(_channels, _storage.Object, _mqtt.Object, _identity, NullLogger<HistoryChoiceService>.Instance);
        await service.EnsureLoadedAsync();
        return service;
    }

    private Dictionary<string, JsonElement> SavedDms() => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(_store[HistoryChoiceService.StorageKey])!;

    private static long Now(TimeSpan offset) => DateTimeOffset.UtcNow.Add(offset).ToUnixTimeMilliseconds();

    [Fact]
    public async Task EverythingLoadsByDefault_WithNoStartingPoint()
    {
        var s = await CreateAsync();
        Assert.True(s.Loads(Chan));
        Assert.True(s.Loads(Dm));
        Assert.True(s.Loads(ConversationKey.ForChannel("Unknown")));
        Assert.Null(s.FromMs(Chan));
        Assert.Null(s.FromMs(Dm));
    }

    [Fact]
    public async Task TurningAChannelOff_ThenOn_SetsTheStartingPointFromTheRelayClock()
    {
        var offset = TimeSpan.FromHours(2);
        _mqtt.SetupGet(m => m.RelayClockOffset).Returns(offset);
        var s = await CreateAsync();

        await s.SetLoadAsync(Chan, false);
        Assert.False(s.Loads(Chan));
        Assert.Null(s.FromMs(Chan)); // turning off sets nothing

        var before = Now(offset);
        await s.SetLoadAsync(Chan, true);
        var after = Now(offset);

        Assert.True(s.Loads(Chan));
        Assert.InRange(s.FromMs(Chan)!.Value, before, after);
        Assert.Equal(s.FromMs(Chan), _channels.Find("LongFast")!.HistoryFromMs); // saved in the channel's record
    }

    [Fact]
    public async Task TurningOff_KeepsAnEarlierStartingPoint_AndNoChangeDoesNothing()
    {
        var s = await CreateAsync();
        await s.SetLoadAsync(Chan, false);
        await s.SetLoadAsync(Chan, true);
        var from = s.FromMs(Chan);
        var raised = 0;
        s.OnChanged += () => raised++;

        await s.SetLoadAsync(Chan, true); // already on
        Assert.Equal(0, raised);

        await s.SetLoadAsync(Chan, false);
        Assert.Equal(from, s.FromMs(Chan));
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task AnUnknownChannel_IsIgnored()
    {
        var s = await CreateAsync();
        var raised = 0;
        s.OnChanged += () => raised++;

        await s.SetLoadAsync(ConversationKey.ForChannel("Nope"), false);

        Assert.True(s.Loads(ConversationKey.ForChannel("Nope")));
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task ADm_IsSaved_AndLoadedAgain()
    {
        var s = await CreateAsync();
        await s.SetLoadAsync(Dm, false);
        Assert.False(s.Loads(Dm));
        await s.SetLoadAsync(ConversationKey.ForDirect(0x77), false);
        await s.SetLoadAsync(ConversationKey.ForDirect(0x77), true);
        var from77 = s.FromMs(ConversationKey.ForDirect(0x77));
        Assert.NotNull(from77);

        var again = await CreateAsync();

        Assert.False(again.Loads(Dm));
        Assert.Null(again.FromMs(Dm));
        Assert.True(again.Loads(ConversationKey.ForDirect(0x77)));
        Assert.Equal(from77, again.FromMs(ConversationKey.ForDirect(0x77)));
    }

    [Fact]
    public async Task OnlyNonDefaultDmEntriesAreSaved()
    {
        var s = await CreateAsync();
        Assert.False(_store.ContainsKey(HistoryChoiceService.StorageKey));

        await s.SetLoadAsync(Dm, false);
        Assert.Equal(["4660"], SavedDms().Keys);

        // On again has a starting point, so the entry stays (a default entry would be on with none).
        await s.SetLoadAsync(Dm, true);
        Assert.True(SavedDms()["4660"].GetProperty("Load").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, SavedDms()["4660"].GetProperty("FromMs").ValueKind);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    [InlineData("{\"4660\":{\"Load\":\"nope\"}}")]
    public async Task UnreadableSavedData_MeansTheDefault(string saved)
    {
        _store[HistoryChoiceService.StorageKey] = saved;
        var s = await CreateAsync();
        Assert.True(s.Loads(Dm));
        Assert.Null(s.FromMs(Dm));
    }

    [Fact]
    public async Task InvalidEntries_AreDropped_AndValidOnesKept()
    {
        _store[HistoryChoiceService.StorageKey] =
            """{"4660":{"Load":false,"FromMs":null},"abc":{"Load":false},"-5":{"Load":false},"9":null,"10":{"Load":true,"FromMs":null},"11":{"Load":true,"FromMs":-3},"12":{"Load":true,"FromMs":777}}""";
        var s = await CreateAsync();

        Assert.False(s.Loads(Dm));
        Assert.True(s.Loads(ConversationKey.ForDirect(9)));
        Assert.True(s.Loads(ConversationKey.ForDirect(10)));
        Assert.Null(s.FromMs(ConversationKey.ForDirect(11)));
        Assert.Equal(777, s.FromMs(ConversationKey.ForDirect(12)));
    }

    [Fact]
    public async Task OurKeyChange_ClearsEveryDmStartingPoint_AndKeepsTheSwitches()
    {
        var s = await CreateAsync();
        await s.SetLoadAsync(Dm, false);
        await s.SetLoadAsync(ConversationKey.ForDirect(0x77), false);
        await s.SetLoadAsync(ConversationKey.ForDirect(0x77), true); // on again: has a starting point
        Assert.NotNull(s.FromMs(ConversationKey.ForDirect(0x77)));

        await _identity.RegenerateAsync();
        await Eventually(() => s.FromMs(ConversationKey.ForDirect(0x77)) is null);

        Assert.False(s.Loads(Dm));
        Assert.True(s.Loads(ConversationKey.ForDirect(0x77)));
        Assert.False(SavedDms().ContainsKey("119")); // on with no starting point is the default again: not saved
        Assert.True(SavedDms().ContainsKey("4660"));
    }

    [Fact]
    public async Task ARename_DoesNotClearTheDmStartingPoints()
    {
        var s = await CreateAsync();
        await s.SetLoadAsync(Dm, false);
        await s.SetLoadAsync(Dm, true);
        var from = s.FromMs(Dm);

        await _identity.UpdateNamesAsync("New name", "NN");
        await Task.Delay(50);

        Assert.Equal(from, s.FromMs(Dm));
    }

    [Fact]
    public async Task AKeyChangeDoesNotTouchAChannelsChoice()
    {
        var s = await CreateAsync();
        await s.SetLoadAsync(Chan, false);
        await s.SetLoadAsync(Chan, true);
        var from = s.FromMs(Chan);

        await _identity.RegenerateAsync();
        await Task.Delay(50);

        Assert.Equal(from, s.FromMs(Chan)); // channels are named by name and key, not by our node
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }
}
