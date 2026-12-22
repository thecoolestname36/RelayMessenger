using Google.Protobuf;
using Meshtastic.Protobufs;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class ChannelLinkTests
{
    private const string Aes256 = "1PG7OiApB1nwvP+rz05pAQ1PG7OiApB1nwvP+rz05pA=";
    private static readonly ChannelConfig Trail = new("Trailhead", Aes256);

    private static string Payload(ChannelSet set) => Convert.ToBase64String(set.ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Fact]
    public void ShareUrl_PutsThePayloadInTheFragment_AndRoundTrips()
    {
        var url = ChannelLink.ShareUrl("https://messenger.example.org/", Trail);

        Assert.StartsWith("https://messenger.example.org/#channel=", url);
        Assert.DoesNotContain("?", url); // the key never goes in the query (sent to the server)
        Assert.DoesNotContain("+", url);
        Assert.DoesNotContain("/", url["https://".Length..].Split('#')[1]);
        Assert.True(ChannelLink.TryParse(url, out var channels, out var error), error);
        Assert.Equal(Trail, Assert.Single(channels));
    }

    [Fact]
    public void ShareUrl_DropsTheCurrentQueryAndFragment()
    {
        var url = ChannelLink.ShareUrl("https://host/?x=1#old", Trail);
        Assert.StartsWith("https://host/#channel=", url);
    }

    [Theory]
    [InlineData("AQ==")]
    [InlineData("")]
    [InlineData("AAECAwQFBgcICQoLDA0ODw==")]
    public void Encode_KeepsEveryKeyKind(string psk)
    {
        var channel = new ChannelConfig("Ops", psk);
        Assert.True(ChannelLink.TryParse(ChannelLink.Encode(channel), out var channels, out _));
        Assert.Equal(channel, Assert.Single(channels));
    }

    [Fact]
    public void Encode_RefusesAnInvalidChannel()
        => Assert.Throws<ArgumentException>(() => ChannelLink.Encode(new ChannelConfig("Far too long a name", "AQ==")));

    [Fact]
    public void TryParse_ReadsAQueryParameterToo()
    {
        var payload = ChannelLink.Encode(Trail);
        Assert.True(ChannelLink.TryParse($"https://host/?channel={payload}", out var channels, out _));
        Assert.Equal(Trail, Assert.Single(channels));
    }

    [Fact]
    public void TryParse_ReadsTheMeshtasticDefaultLink()
    {
        // The Meshtastic apps' link for an unnamed LongFast primary with the default key.
        Assert.True(ChannelLink.TryParse("https://meshtastic.org/e/#CgMSAQESBggBQANIAQ", out var channels, out var error), error);
        Assert.Equal(new ChannelConfig("LongFast", "AQ=="), Assert.Single(channels));
    }

    [Fact]
    public void TryParse_ReadsAMeshtasticLinkWithSeveralChannelsAndAddTrue()
    {
        var set = new ChannelSet { LoraConfig = new Config.Types.LoRaConfig { UsePreset = true, ModemPreset = Config.Types.LoRaConfig.Types.ModemPreset.MediumFast } };
        set.Settings.Add(new ChannelSettings { Psk = ByteString.CopyFrom(1) });
        set.Settings.Add(new ChannelSettings { Name = "Family", Psk = ByteString.CopyFrom(Convert.FromBase64String(Aes256)) });

        Assert.True(ChannelLink.TryParse($"https://meshtastic.org/e/#{Payload(set)}?add=true", out var channels, out var error), error);

        Assert.Equal([new ChannelConfig("MediumFast", "AQ=="), new ChannelConfig("Family", Aes256)], channels);
    }

    [Theory]
    [InlineData(Config.Types.LoRaConfig.Types.ModemPreset.LongModerate, "LongMod")]
    [InlineData(Config.Types.LoRaConfig.Types.ModemPreset.ShortTurbo, "ShortTurbo")]
    [InlineData(Config.Types.LoRaConfig.Types.ModemPreset.LongFast, "LongFast")]
    public void PresetName_FollowsFirmware(Config.Types.LoRaConfig.Types.ModemPreset preset, string name)
        => Assert.Equal(name, ChannelLink.PresetName(new Config.Types.LoRaConfig { UsePreset = true, ModemPreset = preset }));

    [Fact]
    public void PresetName_IsLongFastWithoutLoraSettings() => Assert.Equal("LongFast", ChannelLink.PresetName(null));

    [Fact]
    public void TryParse_AcceptsTheBarePayload_AndStandardBase64()
    {
        var payload = ChannelLink.Encode(Trail);
        Assert.True(ChannelLink.TryParse(payload, out var a, out _));
        Assert.True(ChannelLink.TryParse("channel=" + payload, out var b, out _));
        var standard = payload.Replace('-', '+').Replace('_', '/');
        Assert.True(ChannelLink.TryParse(standard, out var c, out _));
        Assert.Equal(Trail, Assert.Single(a));
        Assert.Equal(Trail, Assert.Single(b));
        Assert.Equal(Trail, Assert.Single(c));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://example.org/somewhere")]
    [InlineData("https://host/#channel=%%%")]
    [InlineData("not base64 at all!")]
    [InlineData("https://host/#channel=A")]
    public void TryParse_RefusesWhatIsNotALink(string input)
    {
        Assert.False(ChannelLink.TryParse(input, out var channels, out var error));
        Assert.Empty(channels);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void TryParse_RefusesHugeInputUnread()
        => Assert.False(ChannelLink.TryParse(new string('A', ChannelLink.MaxInputLength + 1), out _, out _));

    [Fact]
    public void TryParse_RefusesMoreThanARadioHolds()
    {
        var set = new ChannelSet();
        for (var i = 0; i <= ChannelLink.MaxChannels; i++) set.Settings.Add(new ChannelSettings { Name = $"C{i}", Psk = ByteString.CopyFrom(1) });
        Assert.False(ChannelLink.TryParse(Payload(set), out _, out _));
    }

    [Fact]
    public void TryParse_RefusesAnUnusableChannel()
    {
        var set = new ChannelSet();
        set.Settings.Add(new ChannelSettings { Name = "Bad/Name", Psk = ByteString.CopyFrom(1) });
        Assert.False(ChannelLink.TryParse(Payload(set), out _, out var error));
        Assert.Contains("Bad/Name", error);
    }

    [Fact]
    public void TryParse_KeepsTheFirstOfTwoChannelsWithOneName()
    {
        var set = new ChannelSet();
        set.Settings.Add(new ChannelSettings { Name = "Ops", Psk = ByteString.CopyFrom(1) });
        set.Settings.Add(new ChannelSettings { Name = "Ops", Psk = ByteString.CopyFrom(2) });
        Assert.True(ChannelLink.TryParse(Payload(set), out var channels, out _));
        Assert.Equal(new ChannelConfig("Ops", "AQ=="), Assert.Single(channels));
    }

    [Theory]
    [InlineData("https://host/#channel=ABC", "https://host/")]
    [InlineData("https://host/?channel=ABC", "https://host/")]
    [InlineData("https://host/?a=1&channel=ABC&b=2", "https://host/?a=1&b=2")]
    [InlineData("https://host/?a=1#channel=ABC", "https://host/?a=1")]
    [InlineData("https://host/#x=1&channel=ABC", "https://host/#x=1")]
    [InlineData("https://host/?channel=ABC#frag", "https://host/#frag")]
    public void TryTakeFromUri_ReturnsThePayloadAndTheAddressWithoutIt(string uri, string clean)
    {
        Assert.True(ChannelLink.TryTakeFromUri(uri, out var payload, out var rest));
        Assert.Equal("ABC", payload);
        Assert.Equal(clean, rest);
    }

    [Theory]
    [InlineData("https://host/")]
    [InlineData("https://host/?other=1#x")]
    [InlineData("https://host/#channel=")]
    public void TryTakeFromUri_IgnoresAddressesWithoutAnInvite(string uri)
        => Assert.False(ChannelLink.TryTakeFromUri(uri, out _, out _));

    // Firmware Channels::getKey: a SECONDARY with psk.size == 0 takes getKey(primaryIndex); a single 0x00 byte (AA==) is
    // "encryption off" on any channel; an empty primary stays unencrypted.
    [Fact]
    public void ChannelLink_EmptySecondaryPsk_UsesThePrimaryKey()
    {
        var set = new ChannelSet();
        set.Settings.Add(new ChannelSettings { Name = "Primary", Psk = ByteString.CopyFrom(Convert.FromBase64String(Aes256)) });
        set.Settings.Add(new ChannelSettings { Name = "Second", Psk = ByteString.Empty });
        set.Settings.Add(new ChannelSettings { Name = "Off", Psk = ByteString.CopyFrom(0) });
        Assert.True(ChannelLink.TryParse(Payload(set), out var channels, out var error), error);
        Assert.Equal(Aes256, channels[0].Psk);
        Assert.Equal(Aes256, channels[1].Psk);
        Assert.Equal("AA==", channels[2].Psk);

        var open = new ChannelSet();
        open.Settings.Add(new ChannelSettings { Name = "Open", Psk = ByteString.Empty });
        open.Settings.Add(new ChannelSettings { Name = "Open2", Psk = ByteString.Empty });
        Assert.True(ChannelLink.TryParse(Payload(open), out var both, out _));
        Assert.All(both, c => Assert.Equal(string.Empty, c.Psk));
    }
}

public class ChannelJoinTests
{
    private const string KeyA = "AAECAwQFBgcICQoLDA0ODw==";
    private const string KeyB = "Dw4NDAsKCQgHBgUEAwIBAA==";
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly ChannelService _channels;
    private string? _saved;

    public ChannelJoinTests()
    {
        _storage.Setup(s => s.SetItemAsync("mesh_channels", It.IsAny<string>())).Callback<string, string>((_, v) => _saved = v).Returns(Task.CompletedTask);
        _channels = TestChannels.WithLongFast(_storage.Object);
    }

    [Fact]
    public void Match_ComparesByNameThenKeyBytes()
    {
        ChannelConfig[] saved = [new("LongFast", "AQ=="), new("Ops", KeyA)];
        Assert.Equal(ChannelMatch.New, ChannelService.Match(saved, new ChannelConfig("Other", KeyA)));
        Assert.Equal(ChannelMatch.Joined, ChannelService.Match(saved, new ChannelConfig("Ops", KeyA)));
        Assert.Equal(ChannelMatch.Joined, ChannelService.Match(saved, new ChannelConfig(" Ops ", " " + KeyA)));
        Assert.Equal(ChannelMatch.KeyDiffers, ChannelService.Match(saved, new ChannelConfig("Ops", KeyB)));
        Assert.Equal(ChannelMatch.New, ChannelService.Match(saved, new ChannelConfig("ops", KeyA))); // threads are keyed by the exact name
    }

    [Fact]
    public async Task Join_AddsANewChannelAfterTheOthers_NeverAsPrimary()
    {
        var changed = 0;
        _channels.OnChannelsChanged += () => changed++;

        await _channels.JoinAsync([new ChannelConfig("Ops", KeyA)]);

        Assert.Equal(["LongFast", "Ops"], _channels.Configs.Select(c => c.Name));
        Assert.Equal("LongFast", _channels.Primary!.Name);
        Assert.Equal(1, changed);
        Assert.Contains("Ops", _saved);
    }

    [Fact]
    public async Task Join_ReplacesTheKeyOfASavedName_InItsSlot()
    {
        await _channels.SaveAsync([new("LongFast", "AQ=="), new("Ops", KeyA), new("Family", KeyA)]);

        await _channels.JoinAsync([new ChannelConfig("Ops", KeyB)]);

        Assert.Equal([new("LongFast", "AQ=="), new("Ops", KeyB), new("Family", KeyA)], _channels.Configs);
    }

    [Fact]
    public async Task Join_SavesNothingWhenAlreadyJoined()
    {
        await _channels.SaveAsync([new("LongFast", "AQ=="), new("Ops", KeyA)]);
        _saved = null;
        var changed = 0;
        _channels.OnChannelsChanged += () => changed++;

        await _channels.JoinAsync([new ChannelConfig("Ops", KeyA), new ChannelConfig("LongFast", "AQ==")]);

        Assert.Null(_saved);
        Assert.Equal(0, changed);
    }

    [Fact]
    public async Task EnsureLoaded_ReadsStorageOnce()
    {
        await Task.WhenAll(_channels.EnsureLoadedAsync(), _channels.EnsureLoadedAsync());
        await _channels.EnsureLoadedAsync();
        _storage.Verify(s => s.GetItemAsync("mesh_channels"), Times.Once);
    }

    [Fact]
    public void Invites_OfferAndDismiss()
    {
        var invites = new ChannelInvites();
        var changed = 0;
        invites.OnChanged += () => changed++;

        Assert.True(invites.Offer(ChannelLink.ShareUrl("https://host/", new ChannelConfig("Ops", KeyA))));
        Assert.Equal(new ChannelConfig("Ops", KeyA), Assert.Single(invites.Pending!));
        Assert.Null(invites.Error);

        Assert.False(invites.Offer("https://host/#channel=%%%"));
        Assert.Null(invites.Pending);
        Assert.NotNull(invites.Error);

        invites.Dismiss();
        Assert.Null(invites.Pending);
        Assert.Null(invites.Error);
        Assert.Equal(3, changed);
    }
}

public class QrSvgTests
{
    private const string Link = "https://messenger.example.org/#channel=CiwSICcAdU1AkFHfaHQF9xgC2alc4KeReMAr2zKfku-TTJBjGghJbnZpdGUwOQ";

    [Fact]
    public void Svg_DrawsExactlyTheModuleGrid()
    {
        var modules = QrSvg.Modules(Link);
        var svg = QrSvg.Render(Link, "QR");
        var size = modules.Length;
        Assert.Contains($"viewBox=\"0 0 {size} {size}\"", svg);

        // Paint the path's runs back onto a grid: it must be the same grid.
        var drawn = new bool[size][];
        for (var i = 0; i < size; i++) drawn[i] = new bool[size];
        var d = System.Text.RegularExpressions.Regex.Match(svg, "<path fill=\"#000\" d=\"([^\"]*)\"").Groups[1].Value;
        foreach (System.Text.RegularExpressions.Match run in System.Text.RegularExpressions.Regex.Matches(d, @"M(\d+) (\d+)h(\d+)v1h-\d+z"))
        {
            int x = int.Parse(run.Groups[1].Value), y = int.Parse(run.Groups[2].Value), w = int.Parse(run.Groups[3].Value);
            for (var i = 0; i < w; i++) drawn[y][x + i] = true;
        }
        for (var y = 0; y < size; y++) Assert.Equal(modules[y], drawn[y]);
    }

    [Fact]
    public void Grid_HasTheQuietZoneAndFinderPatterns()
    {
        var m = QrSvg.Modules(Link);
        var size = m.Length;
        Assert.Equal(0, (size - 8 - 21) % 4); // 4-module quiet zone each side, QR versions grow by 4
        Assert.All(m.Take(4).Concat(m.TakeLast(4)), row => Assert.DoesNotContain(true, row));
        // A finder pattern's outer ring at the top-left, top-right and bottom-left corners.
        foreach (var (ox, oy) in new[] { (4, 4), (size - 11, 4), (4, size - 11) })
            for (var i = 0; i < 7; i++)
            {
                Assert.True(m[oy][ox + i]); Assert.True(m[oy + 6][ox + i]);
                Assert.True(m[oy + i][ox]); Assert.True(m[oy + i][ox + 6]);
            }
    }

    [Fact]
    public void Label_IsEscaped()
        => Assert.Contains("aria-label=\"Join &lt;b&gt;\"", QrSvg.Render(Link, "Join <b>"));
}
