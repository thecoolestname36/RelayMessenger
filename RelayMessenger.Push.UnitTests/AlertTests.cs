using System.Security.Cryptography;
using System.Threading.Channels;
using Meshtastic.Protobufs;
using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Shared;

namespace RelayMessenger.Push.UnitTests;

/// <summary>Which packets alert whom.</summary>
public sealed class AlertTests : IDisposable
{
    private readonly TestDirectory _dir = new();
    private readonly TestClock _clock = new();
    private readonly Channel<PushJob> _jobs = System.Threading.Channels.Channel.CreateUnbounded<PushJob>();
    private readonly TestBrowser _anna = new("https://fcm.googleapis.com/fcm/send/anna");
    private readonly TestBrowser _bert = new("https://fcm.googleapis.com/fcm/send/bert");
    private readonly SubscriptionStore _store;
    private readonly Alerts _alerts;

    public AlertTests()
    {
        _store = new SubscriptionStore(_dir.SubscriptionFile, _clock, NullLogger.Instance);
        foreach (var browser in new[] { _anna, _bert })
            _store.Replace(browser.Key, browser.Endpoint, browser.P256dh, browser.Auth, [new("MediumFast", "k")]);
        var channels = new[] { new PushChannel(Mesh.MediumFast, TestDirectory.ApiKey), new PushChannel(MeshChannelKey.From("Hiking", TestDirectory.HikingPsk)!, TestDirectory.HikingApiKey) };
        _alerts = new Alerts("US", channels, _store, _jobs.Writer, _clock, NullLogger.Instance);
    }

    public void Dispose() => _dir.Dispose();

    /// <summary>The endpoints alerted by one packet.</summary>
    private string[] Alerted(byte[] payload, string? topic = null)
    {
        _alerts.OnPacket(topic ?? Mesh.Topic(), payload);
        var alerted = new List<string>();
        while (_jobs.Reader.TryRead(out var job))
        {
            Assert.Equal("MediumFast", job.Channel);
            alerted.Add(job.To.Endpoint);
        }
        return [.. alerted.Order()];
    }

    private string[] Both => [_anna.Endpoint, _bert.Endpoint];

    [Fact]
    public void Text_AlertsEverySubscriberOfTheChannel() => Assert.Equal(Both, Alerted(Mesh.Envelope()));

    [Fact]
    public void Text_DoesNotAlertItsOwnSender() => Assert.Equal([_bert.Endpoint], Alerted(Mesh.Envelope(from: _anna.Node)));

    [Fact]
    public void AddressedText_AlertsOnlyTheAddressee()
    {
        Assert.Equal([_bert.Endpoint], Alerted(Mesh.Envelope(id: 1, to: _bert.Node)));
        Assert.Empty(Alerted(Mesh.Envelope(id: 2, to: 0x12345678)));
    }

    [Fact]
    public void AReaction_AlertsLikeAnyText() => Assert.Equal(Both, Alerted(Mesh.Envelope(emoji: 1)));

    /// <summary>Anyone who can publish to the topic can make one, without the channel's key.</summary>
    [Fact]
    public void APlaintextPacket_IsIgnored_AndDoesNotHideTheEncryptedOne()
    {
        Assert.Empty(Alerted(Mesh.Envelope(id: 3, encrypted: false)));
        Assert.Equal(Both, Alerted(Mesh.Envelope(id: 3)));
    }

    [Fact]
    public void APacketThatDoesNotDecrypt_UnderTheRightChannelHash_IsIgnored()
    {
        var otherKey = MeshChannelKey.From("MediumFast", Convert.ToBase64String(Enumerable.Repeat((byte)9, 16).ToArray()))!;
        var envelope = ServiceEnvelope.Parser.ParseFrom(Mesh.Envelope(key: otherKey));
        envelope.Packet.Channel = Mesh.MediumFast.Hash;
        Assert.Empty(Alerted(Google.Protobuf.MessageExtensions.ToByteArray(envelope)));
    }

    [Fact]
    public void ATextWithNothingInIt_IsIgnored() => Assert.Empty(Alerted(Mesh.Envelope(text: "")));

    [Theory]
    [InlineData(PortNum.PositionApp)]
    [InlineData(PortNum.NodeinfoApp)]
    [InlineData(PortNum.TelemetryApp)]
    [InlineData(PortNum.RoutingApp)]
    public void OtherKinds_NeverAlert(PortNum port) => Assert.Empty(Alerted(Mesh.Envelope(port: port)));

    /// <summary>Position requests do not alert in the POC.</summary>
    [Fact]
    public void APositionRequest_DoesNotAlert() => Assert.Empty(Alerted(Mesh.Envelope(to: _bert.Node, port: PortNum.PositionApp, wantResponse: true)));

    [Fact]
    public void AnyOtherTopic_IsDropped()
    {
        foreach (var topic in new[] { "msh/US/2/e/PKI/!0000aaaa", "msh/US/2/e/mediumfast/!0000aaaa", "msh/US/2/e/MediumFastX/!0000aaaa",
                     "msh/EU_868/2/e/MediumFast/!0000aaaa", "msh/US/2/json/MediumFast/!0000aaaa", "msh/US/2/e/Other/!0000aaaa", "relay/resp", "msh/US/2/e/" })
            Assert.Empty(Alerted(Mesh.Envelope(), topic));
        Assert.Equal(Both, Alerted(Mesh.Envelope(), "msh/US/2/e/MediumFast"));
    }

    [Fact]
    public void ARepeatFromAnotherGateway_DoesNotAlertAgain_ForTenMinutes()
    {
        Assert.Equal(Both, Alerted(Mesh.Envelope(id: 7)));
        Assert.Empty(Alerted(Mesh.Envelope(id: 7), "msh/US/2/e/MediumFast/!0000bbbb"));
        Assert.Equal(Both, Alerted(Mesh.Envelope(id: 8)));
        Assert.Equal(Both, Alerted(Mesh.Envelope(id: 7, from: 0x01020304))); // same id, another sender
        _clock.Now += SeenPackets.Window;
        Assert.Equal(Both, Alerted(Mesh.Envelope(id: 7)));
    }

    [Fact]
    public void APacketWithoutAnId_IsNeverTakenForARepeat()
    {
        Assert.Equal(Both, Alerted(Mesh.Envelope(id: 0)));
        Assert.Equal(Both, Alerted(Mesh.Envelope(id: 0)));
    }

    [Fact]
    public void ACopyThatCannotBeRead_DoesNotHideALaterGoodOne()
    {
        var otherKey = MeshChannelKey.From("MediumFast", Convert.ToBase64String(Enumerable.Repeat((byte)9, 16).ToArray()))!;
        Assert.Empty(Alerted(Mesh.Envelope(id: 5, key: otherKey)));
        Assert.Equal(Both, Alerted(Mesh.Envelope(id: 5)));
    }

    [Fact]
    public void AnEncryptedPacketWithAnotherChannelHash_IsNotDecrypted()
    {
        var envelope = ServiceEnvelope.Parser.ParseFrom(Mesh.Envelope());
        envelope.Packet.Channel ^= 1;
        Assert.Empty(Alerted(Google.Protobuf.MessageExtensions.ToByteArray(envelope)));
    }

    [Fact]
    public void Junk_IsIgnored()
    {
        Assert.Empty(Alerted([0xFF, 0xFF, 0xFF]));
        Assert.Empty(Alerted([]));
    }

    [Fact]
    public void SeenPackets_ForgetsTheOldestFirst()
    {
        var seen = new SeenPackets(_clock);
        for (uint i = 1; i <= SeenPackets.Capacity + 1; i++) seen.Add(1, i);
        Assert.False(seen.Contains(1, 1));
        Assert.True(seen.Contains(1, 2));
        Assert.True(seen.Contains(1, SeenPackets.Capacity + 1));
    }

    [Fact]
    public void ChannelKey_HasTheMeshtasticHash_AndIsAesCtrWithThePacketNonce()
    {
        Assert.Equal(8, MeshChannelKey.From("LongFast", "AQ==")!.Hash);
        var input = RandomNumberGenerator.GetBytes(40);
        // CTR by hand: the counter block is packet id (u64 LE) | from (u32 LE) | 0, counted up as one big-endian number.
        using var aes = Aes.Create();
        aes.Key = Mesh.MediumFast.Key;
        var counter = Convert.FromHexString("04030201000000000807060500000000");
        var expected = new byte[input.Length];
        for (var block = 0; block < 3; block++)
        {
            var stream = aes.EncryptEcb(counter, PaddingMode.None);
            for (var i = block * 16; i < Math.Min(input.Length, block * 16 + 16); i++) expected[i] = (byte)(input[i] ^ stream[i % 16]);
            counter[15]++;
        }
        Assert.Equal(expected, Mesh.MediumFast.Transform(input, 0x05060708, 0x01020304));
    }

    [Theory]
    [InlineData("")]
    [InlineData("AA==")]
    [InlineData("AQI=")]
    [InlineData("not base64")]
    public void ChannelKey_RefusesUnencryptedAndOddPsks(string psk) => Assert.Null(MeshChannelKey.From("x", psk));
}
