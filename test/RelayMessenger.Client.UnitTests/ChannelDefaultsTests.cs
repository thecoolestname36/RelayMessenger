using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Options;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The operator's starting channel (appsettings DefaultChannel): used on a first run, never over saved channels.</summary>
public class ChannelDefaultsTests
{
    private const string Key16 = "AAECAwQFBgcICQoLDA0ODw==";
    private readonly Mock<IStorageInterop> _storage = new();
    private string? _saved;

    private ChannelService New(string? stored, DefaultChannelOptions? configured = null)
    {
        _saved = stored;
        _storage.Setup(s => s.GetItemAsync("mesh_channels")).ReturnsAsync(() => _saved);
        _storage.Setup(s => s.SetItemAsync("mesh_channels", It.IsAny<string>())).Callback<string, string>((_, v) => _saved = v).Returns(Task.CompletedTask);
        return new ChannelService(_storage.Object, NullLogger<ChannelService>.Instance, Microsoft.Extensions.Options.Options.Create(configured ?? new DefaultChannelOptions()));
    }

    [Fact]
    public async Task NothingConfigured_StartsWithDefault_NotSharingPosition()
    {
        var c = New(null);
        await c.LoadAsync();
        Assert.Equal(["Default"], c.Configs.Select(x => x.Name));
        Assert.Equal("AQ==", c.Configs[0].Psk);
        Assert.False(c.Configs[0].BroadcastPosition);
        Assert.Null(c.BroadcastChannel);
    }

    [Fact]
    public async Task FirstRun_StartsWithTheConfiguredChannel_InPlaceOfLongFast()
    {
        var c = New(null, new DefaultChannelOptions { Name = " Local ", Psk = Key16, BroadcastPosition = true, PositionPrecision = 13 });
        await c.LoadAsync();
        Assert.Equal(["Local"], c.Configs.Select(x => x.Name));
        Assert.Null(c.Primary); // it has no number, and sends Direct, as every channel at first
        Assert.Equal(DeliveryMode.Direct, c.Configs[0].SendsAs);
        Assert.Equal(Key16, c.Configs[0].Psk);
        Assert.Equal(13, c.Configs[0].PositionPrecision);
        Assert.Equal("Local", c.BroadcastChannel?.Name);
    }

    [Fact]
    public void Constructed_ShowsTheConfiguredChannel_BeforeTheSavedOnesLoad()
    {
        var c = New(null, new DefaultChannelOptions { Name = "Local", Psk = Key16 });
        Assert.Equal("Local", c.Configs[0].Name);
    }

    [Fact]
    public async Task PositionSharing_IsOffUnlessSet()
    {
        var c = New(null, new DefaultChannelOptions { Name = "Local", Psk = Key16 });
        await c.LoadAsync();
        Assert.Null(c.BroadcastChannel);
    }

    [Fact]
    public async Task SavedChannels_AlwaysWinOverTheConfiguration()
    {
        var c = New("""[{"Name":"Mine","Psk":"AQ==","PositionPrecision":13,"Number":2,"Mode":1}]""", new DefaultChannelOptions { Name = "Local", Psk = Key16 });
        await c.LoadAsync();
        Assert.Equal(["Mine"], c.Configs.Select(x => x.Name));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""[{"Name":"Mine","Psk":"AQ==","PositionPrecision":13,"BroadcastPosition":false,"PositionRequests":false,"ShowOnMap":true}]""")] // from before a channel had a mode
    [InlineData("""[{"Name":"Mine","Psk":"AQ==","Number":8,"Mode":0}]""")]                                                                 // no such number
    [InlineData("""[{"Name":"Mine","Psk":"AQ==","Mode":1},{"Name":"Mine","Psk":"","Mode":1}]""")]                                          // one name twice
    public async Task UnreadableSavedChannels_FallBackToTheConfiguration(string saved)
    {
        var c = New(saved, new DefaultChannelOptions { Name = "Local", Psk = Key16 });
        await c.LoadAsync();
        Assert.Equal(["Local"], c.Configs.Select(x => x.Name));
    }

    [Theory]
    [InlineData("Bad", "not base64!")]
    [InlineData("A/B", "AQ==")]
    public async Task InvalidChannel_IsIgnored_LongFastStarts(string name, string psk)
    {
        var c = New(null, new DefaultChannelOptions { Name = name, Psk = psk });
        await c.LoadAsync();
        Assert.Equal(["Default"], c.Configs.Select(x => x.Name));
    }

    [Fact]
    public async Task NothingConfigured_AddingAChannel_Saves()
    {
        var c = New(null);
        await c.LoadAsync();
        await c.SaveAsync([.. c.Configs, new ChannelConfig("MediumFast", "AQ==")]);
        Assert.Equal(["Default", "MediumFast"], c.Configs.Select(x => x.Name));
    }

    [Fact]
    public async Task ATooLongName_IsCutTo11Characters_NotIgnored()
    {
        var c = New(null, new DefaultChannelOptions { Name = "BoulderCountyMesh", Psk = Key16 });
        await c.LoadAsync();
        Assert.Equal(["BoulderCoun"], c.Configs.Select(x => x.Name));
        Assert.Equal(Key16, c.Configs[0].Psk);
    }

    [Fact]
    public async Task AddingAChannel_AfterATooLongConfiguredName_Saves()
    {
        var c = New(null, new DefaultChannelOptions { Name = "DefaultChannel", Psk = "AQ==" });
        await c.LoadAsync();
        await c.SaveAsync([.. c.Configs, new ChannelConfig("MediumFast", "AQ==")]);
        Assert.Equal(["DefaultChan", "MediumFast"], c.Configs.Select(x => x.Name));
    }

    [Fact]
    public async Task PrecisionIsCappedForTheKey()
    {
        var c = New(null, new DefaultChannelOptions { Name = "Pub", Psk = "AQ==", BroadcastPosition = true, PositionPrecision = 19 });
        await c.LoadAsync();
        Assert.Equal(PositionPrecision.Normalize(19, "AQ=="), c.Configs[0].PositionPrecision);
    }

    [Theory]
    [InlineData("ééééé", true)]      // 10 bytes
    [InlineData("éééééé", false)]    // 6 characters, 12 bytes: a radio could not store it
    [InlineData("LongFastttt", true)]
    [InlineData("Lo\tng", false)]
    public void AChannelName_IsLimitedInBytes(string name, bool fits) => Assert.Equal(fits, ChannelService.TryValidate(new ChannelConfig(name, "AQ=="), out _));
}
