using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.UnitTests;

/// <summary>The real controllers in a small host: routes, policies, binding, validation and the ProblemDetails shape.</summary>
public sealed class HistoryControllerTests : IAsyncLifetime
{
    private static readonly KeyedConversationId Fast = HistoryFixture.Fast;
    private static readonly Person Alice = Person.New();
    private static readonly Person Bob = Person.New();

    private TestHost _host = null!;

    public async Task InitializeAsync() => _host = await TestHost.StartAsync();
    public async Task DisposeAsync() => await _host.DisposeAsync();

    private void Approve(params KeyedConversationId[] sides) => _host.Approvals.Add(ApprovalKinds.History, sides);

    /// <summary>A radio's packet on LongFast.</summary>
    private Task FeedAsync(uint id, long after)
        => _host.Services.GetRequiredService<Hosted.HistoryIngest>().OnPacketAsync(new Common.Relay.RelayPacket(TestEnvelope.ChannelTopic("LongFast"),
            TestEnvelope.Channel(5, id, "LongFast", Fast.ChannelHash), HistoryFixture.Props(RelayProperties.SourceRadio, HistoryFixture.Epoch + after)), CancellationToken.None);

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, Person? who, string? trust = null, object? body = null)
        => _host.Client.SendAsync(_host.Request(method, url, who, trust, body));

    private static async Task<T> ReadAsync<T>(HttpResponseMessage r) => (await r.Content.ReadFromJsonAsync<T>(ServicesJson.Options))!;

    private static async Task<(string? Code, int? Status)> ProblemAsync(HttpResponseMessage r)
    {
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        return (doc.RootElement.GetProperty(ServicesErrors.CodeExtension).GetString(), doc.RootElement.GetProperty("status").GetInt32());
    }

    [Theory]
    [InlineData("POST", ServicesRoutes.HistorySync)]
    [InlineData("POST", ServicesRoutes.HistoryPage)]
    [InlineData("POST", ServicesRoutes.HistoryStatus)]
    [InlineData("POST", ServicesRoutes.HistoryCursors)]
    [InlineData("GET", ServicesRoutes.HistoryAdmin)]
    [InlineData("POST", ServicesRoutes.HistoryAdminPurge)]
    public async Task EveryRoute_NeedsAToken(string method, string url)
    {
        var r = await SendAsync(new HttpMethod(method), url, who: null, body: method == "POST" ? new CountResponse(0) : null);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [Fact]
    public async Task WhatIsStored_IsForAdminsToSeeAndToDelete()
    {
        Approve(Fast);
        await FeedAsync(1, 5);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, ServicesRoutes.HistoryAdmin, Alice)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryAdminPurge, Alice, body: new AdminPurgeBody(Everything: true))).StatusCode);

        var overview = await ReadAsync<HistoryAdminOverview>(await SendAsync(HttpMethod.Get, ServicesRoutes.HistoryAdmin, Alice, "admin"));
        Assert.Equal((50_000, 1), (overview.MaxPackets, overview.TotalPackets)); // the store's own limit
        Assert.Equal(400, (int)(await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryAdminPurge, Alice, "admin", new AdminPurgeBody())).StatusCode);
        Assert.InRange((int)(await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryAdminPurge, Alice, "admin")).StatusCode, 400, 415); // no body purges nothing
        var purge = await ReadAsync<CountResponse>(await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryAdminPurge, Alice, "admin", new AdminPurgeBody(Everything: true)));
        Assert.Equal(1, purge.Count);
    }

    /// <summary>What Access does now: asking for history, approving it and taking it back.</summary>
    [Theory]
    [InlineData("GET", "/api/v1/history/leases")]
    [InlineData("POST", "/api/v1/history/leases")]
    [InlineData("DELETE", "/api/v1/history/leases")]
    [InlineData("POST", "/api/v1/history/admin/keep")]
    [InlineData("POST", "/api/v1/history/admin/unkeep")]
    [InlineData("POST", "/api/v1/history/admin/clear-lease")]
    public async Task KeepsAndLeases_AreNoRoutesAnyMore(string method, string url)
        => Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(new HttpMethod(method), url, Alice, "admin", method == "POST" ? new CountResponse(0) : null)).StatusCode);

    [Fact]
    public async Task Cursors_AnswerNoContent_OrAProblemForAChannel()
    {
        var ok = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryCursors, Alice, body: new HistoryCursorsRequest([new HistoryCursor(Person.Dm(Alice, Bob).ToString(), 5)]));
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
        Assert.Empty(await ok.Content.ReadAsByteArrayAsync());

        var channel = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryCursors, Alice, body: new HistoryCursorsRequest([new HistoryCursor(Fast.ToString(), 5)]));
        Assert.Equal(HttpStatusCode.BadRequest, channel.StatusCode);
        Assert.Equal((ServicesErrors.BadRequest, 400), await ProblemAsync(channel));
    }

    [Fact]
    public async Task Sync_ReturnsStatusesAndTheEpoch_InCamelCase()
    {
        Approve(Fast);
        var r = await SendAsync(HttpMethod.Post, ServicesRoutes.HistorySync, Bob, body: Chans.Sync(Bob, Fast));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var raw = await r.Content.ReadAsStringAsync();
        Assert.Contains("\"epochMs\":" + HistoryFixture.Epoch, raw);
        Assert.Contains("\"stored\":true", raw);
        Assert.DoesNotContain("\"request\"", raw); // nulls are left out
        var body = JsonSerializer.Deserialize<HistorySyncResponse>(raw, ServicesJson.Options)!;
        Assert.Equal(Fast.ToString(), Assert.Single(body.Statuses).Conversation);
    }

    [Fact]
    public async Task Sync_BeforeTheFirstConnack_Is503WithTheNotReadyCode()
    {
        await using var cold = await TestHost.StartAsync(connected: false);
        var r = await cold.Client.SendAsync(cold.Request(HttpMethod.Post, ServicesRoutes.HistorySync, Alice, body: new HistorySyncRequest([])));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.Equal((ServicesErrors.NotReady, 503), await ProblemAsync(r));
    }

    [Fact]
    public async Task Page_ReturnsPackets_AndRefusesADmTheCallerIsNotIn_AndAChannelWithoutACertificate()
    {
        var dm = Person.Dm(Alice, Bob);
        Approve(dm);
        var ok = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryPage, Bob, body: new HistoryPageRequest([new ConversationProof(dm.ToString())], 0, null, 10));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Empty((await ReadAsync<HistoryPageResponse>(ok)).Packets);

        var carol = Person.New();
        var refused = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryPage, carol, body: new HistoryPageRequest([new ConversationProof(dm.ToString())], 0, null, 10));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal((ServicesErrors.Forbidden, 403), await ProblemAsync(refused));

        var noCertificate = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryPage, Bob, body: new HistoryPageRequest([new ConversationProof(Fast.ToString())], 0, null, 10));
        Assert.Equal((ServicesErrors.Forbidden, 403), await ProblemAsync(noCertificate));
    }

    [Fact]
    public async Task PackedPackets_AreBase64InJson_AndComeBackByteForByte()
    {
        Approve(Fast);
        var sync = await ReadAsync<HistorySyncResponse>(await SendAsync(HttpMethod.Post, ServicesRoutes.HistorySync, Bob, body: Chans.Sync(Bob, Chans.DirectSide(Fast), Fast)));
        Assert.Equal(Chans.DirectSide(Fast).ToString(), Assert.Single(sync.Stamps).Channel);
        await FeedAsync(id: 6, after: 5);
        Assert.Equal((ServicesErrors.StampNeeded, 409), await ProblemAsync(await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryPage, Bob, body: new HistoryPageRequest([Chans.Entry(Bob, Fast)], 0, null, 10))));
        var r = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryPage, Bob, body: new HistoryPageRequest([Chans.Entry(Bob, Fast)], 0, null, 10, sync.Stamps));
        var page = await ReadAsync<HistoryPageResponse>(r);
        var p = Assert.Single(page.Packets);
        Assert.Equal(TestEnvelope.Channel(5, 6, "LongFast", Fast.ChannelHash), p.Payload);
        Assert.Equal(HistoryFixture.Epoch + 5, p.RelayTimeMs);
    }

    [Theory]
    [InlineData("{\"conversations\":[],\"after\":0,\"before\":null,\"limit\":0}")]
    [InlineData("{\"conversations\":[],\"after\":0,\"before\":null,\"limit\":501}")]
    [InlineData("{\"after\":0,\"limit\":5}")]
    [InlineData("not json")]
    public async Task Page_BadBodies_Are400(string json)
    {
        var request = _host.Request(HttpMethod.Post, ServicesRoutes.HistoryPage, Alice);
        request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        var r = await _host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Page_MoreThan200Conversations_Is400()
    {
        var many = Enumerable.Repeat(Chans.Entry(Alice, Fast), 201).ToArray();
        var r = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryPage, Alice, body: new HistoryPageRequest(many, 0, null, 10));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Status_TellsAMemberWhetherItIsStored()
    {
        var direct = Chans.DirectSide(Fast);
        Approve(direct);
        var r = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryStatus, Alice,
            body: new HistoryStatusRequest([Chans.Entry(Alice, Fast), Chans.Entry(Alice, direct), Chans.Entry(Bob, direct)]));
        Assert.Equal([(Fast.ToString(), false), (direct.ToString(), true)], (await ReadAsync<HistoryStatusResponse>(r)).Statuses.Select(s => (s.Conversation, s.Stored)));
    }
}
