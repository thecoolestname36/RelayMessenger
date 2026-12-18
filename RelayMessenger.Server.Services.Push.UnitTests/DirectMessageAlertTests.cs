using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Server.Services.Push.Services;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.UnitTests;

/// <summary>Direct messages (<c>web/</c>): alerted from the topic alone, only to the subscription of the topic's <c>to</c> key.</summary>
public sealed class DirectMessageAlertTests : IAsyncLifetime
{
    private readonly TestBrowser _anna = new("https://fcm.googleapis.com/fcm/send/anna");
    private readonly TestBrowser _bert = new("https://fcm.googleapis.com/fcm/send/bert");
    // Two keys with one node number (the relay's tests pin the same ones).
    private readonly TestBrowser _one = new(Convert.FromHexString("780a41c347baaec0561cd66f317f20e2a7c66d5b5bf19dc8b853048594e91575"), "https://fcm.googleapis.com/fcm/send/one");
    private readonly TestBrowser _two = new(Convert.FromHexString("98879972d26e005c16d28548f9452bd25bdb57f60e3a3969c4c78969620c6570"), "https://fcm.googleapis.com/fcm/send/two");
    private PushHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = await PushHost.StartAsync();
        foreach (var who in new[] { _anna, _bert, _one })
            Assert.True((await _host.SubscribeAsync(who, c => [], allDirects: true)).IsSuccessStatusCode);
        _host.Keep(KeyedConversationId.Direct(_bert.Node, _anna.Node));
        _host.Keep(KeyedConversationId.Direct(_bert.Node, _one.Node));
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task ADirectText_AlertsTheRecipientsKeyOnly_AsADirectMessageFromItsSender()
    {
        var job = Assert.Single(await _host.FeedAsync(Mesh.Web(WebTopic.Text, to: _anna, from: _bert)));
        Assert.Equal(_anna.Endpoint, job.To.Endpoint);
        Assert.Equal(new PushAlert(1, PushKinds.Direct, From: "!" + _bert.Node.ToString("x8")), job.Alert);
        Assert.Equal(_bert.Endpoint, Assert.Single(await _host.FeedAsync(Mesh.Web(WebTopic.Text, to: _bert, from: _anna, id: 2))).To.Endpoint); // and back: the other one only
    }

    [Fact]
    public async Task ADirectText_NeverAlertsAKeyThatOnlySharesTheRecipientsNodeNumber()
    {
        Assert.Equal(_one.Node, _two.Node);
        Assert.True((await _host.SubscribeAsync(_two, c => [], allDirects: true)).IsSuccessStatusCode);

        var job = Assert.Single(await _host.FeedAsync(Mesh.Web(WebTopic.Text, to: _one, from: _bert)));
        Assert.Equal(_one.Endpoint, job.To.Endpoint);
    }

    [Fact]
    public async Task ADirectText_FromASenderTheRecipientMuted_DoesNotAlert()
    {
        Assert.True((await _host.SubscribeAsync(_anna, c => [], allDirects: true, muted: [_bert.Node])).IsSuccessStatusCode);
        Assert.Empty(await _host.FeedAsync(Mesh.Web(WebTopic.Text, to: _anna, from: _bert)));
    }

    [Fact]
    public async Task ADirectText_FromATrustedNodesNumberUnderAnotherKey_DoesNotAlert()
    {
        _host.Bound[_one.Node] = _one.Key;
        _host.Keep(KeyedConversationId.Direct(_two.Node, _anna.Node));

        Assert.Empty(await _host.FeedAsync(Mesh.Web(WebTopic.Text, to: _anna, from: _two)));
        Assert.Single(await _host.FeedAsync(Mesh.Web(WebTopic.Text, to: _anna, from: _one, id: 2)));
    }

    [Fact]
    public async Task ADirectText_ForARecipientWhoseNodeNumberBelongsToAnotherTrustedKey_DoesNotAlert()
    {
        _host.Bound[_anna.Node] = new TestBrowser().Key;
        Assert.Empty(await _host.FeedAsync(Mesh.Web(WebTopic.Text, to: _anna, from: _bert)));
    }

    [Fact]
    public async Task ADirectText_OfADmNobodyKept_ForADeviceWithoutDirects_OrAMode_DoesNotAlert()
    {
        var carl = new TestBrowser("https://fcm.googleapis.com/fcm/send/carl");
        Assert.True((await _host.SubscribeAsync(carl, c => [], allDirects: true)).IsSuccessStatusCode);
        Assert.Empty(await _host.FeedAsync(Mesh.Web(WebTopic.Text, to: carl, from: _bert)));          // not kept

        Assert.True((await _host.SubscribeAsync(_anna, c => [Entry(c)], allDirects: false)).IsSuccessStatusCode);
        Assert.Empty(await _host.FeedAsync(Mesh.Web(WebTopic.Text, to: _anna, from: _bert, id: 2)));  // does not take direct messages

        Assert.True((await _host.SubscribeAsync(_anna, c => [], allDirects: true)).IsSuccessStatusCode);
        Assert.Empty(await _host.FeedAsync(Mesh.Web(WebTopic.Mode, to: _anna, from: _bert, id: 3)));  // a mode is no message
        Assert.Empty(await _host.FeedAsync(Mesh.Web(WebTopic.Ack, to: _anna, from: _bert, id: 4)));
        Assert.Empty(await _host.FeedAsync(Mesh.Web(WebTopic.React, to: _anna, from: _bert, id: 6))); // a reaction never alerts
        Assert.Single(await _host.FeedAsync(Mesh.Web(WebTopic.Text, to: _anna, from: _bert, id: 5)));
    }

    private PushChannelEntry Entry(ChallengeResponse c) => _host.Entry(c, _anna, TestChannel.Hiking);

    [Theory]
    [InlineData(RelayProperties.SourceWeb, "from")]
    [InlineData(RelayProperties.SourceRadio, "from")]
    [InlineData(null, "from")]
    [InlineData(RelayProperties.SourceWebProven, null)]
    [InlineData(RelayProperties.SourceWebProven, "to")]
    public async Task ADirectText_NotFromAProvenSessionUnderItsOwnKey_DoesNotAlert(string? source, string? key)
    {
        var packet = Mesh.Web(WebTopic.Text, to: _anna, from: _bert, source: source, key: key == "to" ? _anna.Key : key == "from" ? _bert.Key : null);
        Assert.Empty(await _host.FeedAsync(packet));
        Assert.Single(await _host.FeedAsync(Mesh.Web(WebTopic.Text, to: _anna, from: _bert, id: 2)));
    }

    [Fact]
    public async Task ADirectTextSeenAgain_AlertsOnce()
    {
        Assert.Single(await _host.FeedAsync(Mesh.Web(WebTopic.Text, to: _anna, from: _bert, id: 9)));
        Assert.Empty(await _host.FeedAsync(Mesh.Web(WebTopic.Text, to: _anna, from: _bert, id: 9)));
        Assert.Single(await _host.FeedAsync(Mesh.Web(WebTopic.Text, to: _anna, from: _bert, id: 10)));
    }

    [Fact]
    public async Task ADirectText_WhileHistoryIsOff_DoesNotAlert()
    {
        _host.HistoryEnabled = false;
        Assert.Empty(await _host.FeedAsync(Mesh.Web(WebTopic.Text, to: _anna, from: _bert)));
    }

    [Fact]
    public async Task AMeshDirectMessage_ForTheSameNodes_StillAlerts()
    {
        Assert.Single(await _host.FeedAsync(Mesh.Dm(_bert.Node, _anna.Node)));
    }
}
