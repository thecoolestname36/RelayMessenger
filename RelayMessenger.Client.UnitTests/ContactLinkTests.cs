using Google.Protobuf;
using Meshtastic.Protobufs;
using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class ContactLinkTests
{
    private sealed class MemoryStorage : IStorageInterop
    {
        public readonly Dictionary<string, string> Items = new();
        public Task<string?> GetItemAsync(string key) => Task.FromResult(Items.TryGetValue(key, out var v) ? v : null);
        public Task SetItemAsync(string key, string value) { Items[key] = value; return Task.CompletedTask; }
    }

    private static readonly byte[] Token = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();

    private static MeshIdentity Person(string name = "Ada Lovelace", string shortName = "ADA")
        => MeshIdentity.FromPrivateKey(MeshCrypto.GenerateKeyPair().PrivateKey, name, shortName);

    private static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string LinkFor(uint node, byte[] key, string? token = "x", string longName = "N", string shortName = "N")
    {
        var c = new SharedContact { NodeNum = node, User = new User { LongName = longName, ShortName = shortName, PublicKey = ByteString.CopyFrom(key) } };
        return $"https://host/#dm={B64Url(c.ToByteArray())}" + (token is null ? "" : "&t=" + token);
    }

    // ---- The link ----

    [Fact]
    public void AShareUrl_IsTheBaseWithTheContactAndTheTokenInTheFragment_AndReadsBack()
    {
        var p = Person();
        var url = ContactLink.ShareUrl("https://host/app?x=1#old", p, Token);
        Assert.StartsWith("https://host/app#dm=", url);
        Assert.Contains("&t=", url);

        Assert.True(ContactLink.TryParse(url, out var c, out _));
        Assert.Equal(p.NodeNum, c!.Node);
        Assert.Equal(p.PublicKey, c.Key);
        Assert.Equal(("Ada Lovelace", "ADA"), (c.LongName, c.ShortName));
        Assert.Equal(Token, c.Token);
    }

    [Fact]
    public void TakingItFromTheAddress_LeavesTheRest_AndGivesWhatParseReads()
    {
        var p = Person();
        var url = ContactLink.ShareUrl("https://host/", p, Token).Replace("#", "#other=1&") + "&more=2";
        Assert.True(ContactLink.TryTakeFromUri(url, out var link, out var clean));
        Assert.Equal("https://host/#other=1&more=2", clean);
        Assert.True(ContactLink.TryParse(link, out var c, out _));
        Assert.Equal(p.NodeNum, c!.Node);
        Assert.Equal(Token, c.Token);
    }

    [Fact]
    public void AnAddressWithoutAContactLink_IsLeftAlone()
    {
        Assert.False(ContactLink.TryTakeFromUri("https://host/#channel=abc", out _, out var clean));
        Assert.Equal("https://host/#channel=abc", clean);
        Assert.False(ContactLink.TryTakeFromUri("https://host/", out _, out _));
    }

    [Fact]
    public void ALinkWithTheDmPartEmptyOrMissing_IsNotAContactLink()
    {
        Assert.False(ContactLink.TryParse("https://host/#t=abc", out _, out var e));
        Assert.Equal(ContactLinkError.NotAContactLink, e);
        Assert.False(ContactLink.TryParse("", out _, out e));
        Assert.Equal(ContactLinkError.NotAContactLink, e);
    }

    [Fact]
    public void AMeshtasticContactLink_IsNotRead()
    {
        var p = Person();
        var c = new SharedContact { NodeNum = p.NodeNum, User = new User { PublicKey = ByteString.CopyFrom(p.PublicKey) } };
        Assert.False(ContactLink.TryParse($"https://meshtastic.org/v/#{B64Url(c.ToByteArray())}", out _, out var e));
        Assert.Equal(ContactLinkError.NotAContactLink, e);
    }

    [Fact]
    public void ALinkOver2048Characters_IsRefusedUnread()
    {
        var p = Person();
        var url = LinkFor(p.NodeNum, p.PublicKey, longName: new string('a', 40)) + new string('z', 2100);
        Assert.False(ContactLink.TryParse(url, out _, out var e));
        Assert.Equal(ContactLinkError.NotAContactLink, e);
    }

    [Theory]
    [InlineData("!!!not base64!!!")]
    [InlineData("A")]
    [InlineData("AAAA")]
    public void ADamagedPayload_IsRefused_AsDamaged(string payload)
    {
        Assert.False(ContactLink.TryParse($"https://host/#dm={payload}", out _, out var e));
        Assert.Equal(ContactLinkError.Damaged, e);
    }

    [Fact]
    public void AKeyThatIsNot32Bytes_IsDamaged()
    {
        var short31 = new byte[31];
        Assert.False(ContactLink.TryParse(LinkFor(1234, short31), out _, out var e));
        Assert.Equal(ContactLinkError.Damaged, e);
    }

    [Fact]
    public void ANodeNumberThatIsNotTheKeys_IsWrongNode()
    {
        var p = Person();
        Assert.False(ContactLink.TryParse(LinkFor(p.NodeNum + 1, p.PublicKey), out _, out var e));
        Assert.Equal(ContactLinkError.WrongNode, e);
    }

    [Fact]
    public void ANodeNumberThatIsNotUsable_IsWrongNode()
    {
        var p = Person();
        Assert.False(ContactLink.TryParse(LinkFor(2, p.PublicKey), out _, out var e));
        Assert.Equal(ContactLinkError.WrongNode, e);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("!!!")]
    [InlineData("AAAA")] // 3 bytes
    public void AMissingOrBadToken_StillReads_WithoutAToken(string? token)
    {
        var p = Person();
        Assert.True(ContactLink.TryParse(LinkFor(p.NodeNum, p.PublicKey, token), out var c, out _));
        Assert.Null(c!.Token);
    }

    [Fact]
    public void TokensCompare_InConstantTime_AndOnlyWhenEqual()
    {
        Assert.True(ContactLink.TokensEqual(Token, Token.ToArray()));
        Assert.False(ContactLink.TokensEqual(Token, new byte[16]));
        Assert.False(ContactLink.TokensEqual(Token, Token[..15]));
    }

    // ---- Opening ----

    private readonly MemoryStorage _storage = new();
    private readonly NodeService _nodes = new(NullLogger<NodeService>.Instance);
    private readonly MeshIdentityService _identity;
    private readonly DeliveryModeService _delivery;
    private readonly ContactLinks _links;

    public ContactLinkTests()
    {
        _identity = new MeshIdentityService(_storage, NullLogger<MeshIdentityService>.Instance);
        _delivery = new DeliveryModeService(_nodes, _storage, _identity);
        _links = new ContactLinks(_nodes, _identity, _delivery);
    }

    [Fact]
    public async Task OpeningALink_RecordsKeyAndNames_MarksThemSeenNow_KeepsTheToken_AndGivesThePeer()
    {
        var p = Person();
        var r = await _links.OpenAsync(ContactLink.ShareUrl("https://host/", p, Token), 7000);

        Assert.Equal(new ContactOpenResult(ContactOutcome.Opened, p.NodeNum), r);
        Assert.Equal(p.PublicKey, _nodes.GetPublicKey(p.NodeNum));
        Assert.Equal("Ada Lovelace", _nodes.GetUser(p.NodeNum)!.LongName);
        Assert.Equal(7000, _nodes.GetWebSinceMs(p.NodeNum));
        Assert.True(_delivery.LinkOpened(p.NodeNum));
        Assert.Equal(Token, _delivery.InviteFor(p.NodeNum));
        Assert.Equal(DeliveryMode.Direct, _delivery.ModeOf(p.NodeNum));
    }

    [Fact]
    public async Task OpeningALinkWithABadToken_StillOpensTheDm_WithoutAToken()
    {
        var p = Person();
        var r = await _links.OpenAsync(LinkFor(p.NodeNum, p.PublicKey, "bad"), 7000);
        Assert.Equal(ContactOutcome.Opened, r.Outcome);
        Assert.True(_delivery.LinkOpened(p.NodeNum));
        Assert.Null(_delivery.InviteFor(p.NodeNum));
    }

    [Fact]
    public async Task OpeningALink_OfSomeoneAlreadySeenEarlier_KeepsTheEarlierTime()
    {
        var p = Person();
        _nodes.RecordContact(p.NodeNum, p.PublicKey, "Ada", "A", 100);
        _nodes.NoteSeenOnWeb(p.NodeNum, p.PublicKey, 100);
        await _links.OpenAsync(ContactLink.ShareUrl("https://host/", p, Token), 7000);
        Assert.Equal(100, _nodes.GetWebSinceMs(p.NodeNum));
    }

    [Fact]
    public async Task OpeningALink_DoesNotReplaceNamesOnRecord()
    {
        var p = Person();
        _nodes.UpdateUser(new MeshUser(p.NodeNum, "Real", "REAL", p.PublicKey, "", DateTime.UtcNow, ""), DateTime.UnixEpoch.AddMilliseconds(10));
        await _links.OpenAsync(ContactLink.ShareUrl("https://host/", p, Token), 7000);
        Assert.Equal("Real", _nodes.GetUser(p.NodeNum)!.LongName);
    }

    [Fact]
    public async Task OpeningTheUsersOwnLink_DoesNothing()
    {
        var own = await _identity.GetAsync();
        var r = await _links.OpenAsync(ContactLink.ShareUrl("https://host/", own, Token), 7000);
        Assert.Equal(ContactOutcome.OwnLink, r.Outcome);
        Assert.Null(_nodes.GetWebSinceMs(own.NodeNum));
        Assert.False(_delivery.LinkOpened(own.NodeNum));
    }

    [Fact]
    public async Task ALinkWhoseKeyDiffersFromTheOneOnRecord_IsRefused_AndChangesNothing()
    {
        var p = Person();
        var onRecord = Person();
        // Both under p's node number: a key that is not the recorded one for that node.
        _nodes.UpdateUser(new MeshUser(p.NodeNum, "Real", "REAL", onRecord.PublicKey, "", DateTime.UtcNow, ""), DateTime.UnixEpoch.AddMilliseconds(10));
        var r = await _links.OpenAsync(ContactLink.ShareUrl("https://host/", p, Token), 7000);

        Assert.Equal(ContactOutcome.KeyDiffers, r.Outcome);
        Assert.Null(_nodes.GetWebSinceMs(p.NodeNum));
        Assert.False(_delivery.LinkOpened(p.NodeNum));
        Assert.True(_nodes.HasKeyMismatch(p.NodeNum));
        Assert.Equal(onRecord.PublicKey, _nodes.GetPublicKey(p.NodeNum));
    }

    [Theory]
    [InlineData("hello", ContactOutcome.NotAContactLink)]
    [InlineData("https://host/#dm=AAAA", ContactOutcome.Damaged)]
    public async Task ARefusedLink_GivesItsReason_AndPublishesAndRecordsNothing(string input, ContactOutcome expected)
    {
        Assert.Equal(expected, (await _links.OpenAsync(input, 7000)).Outcome);
        Assert.Empty(_nodes.GetUsers());
    }

    [Fact]
    public async Task ALinkWithTheWrongNodeNumber_GivesWrongNode()
    {
        var p = Person();
        var r = await _links.OpenAsync(LinkFor(p.NodeNum + 1, p.PublicKey), 7000);
        Assert.Equal(ContactOutcome.WrongNode, r.Outcome);
        Assert.Empty(_nodes.GetUsers());
    }
}
