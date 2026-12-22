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
    [InlineData("GET", ServicesRoutes.HistoryLeases)]
    [InlineData("DELETE", ServicesRoutes.HistoryLeases)]
    [InlineData("POST", ServicesRoutes.HistoryLeases)]
    [InlineData("GET", ServicesRoutes.HistoryAdmin)]
    [InlineData("POST", ServicesRoutes.HistoryAdminKeep)]
    public async Task EveryRoute_NeedsAToken(string method, string url)
    {
        var r = await SendAsync(new HttpMethod(method), url, who: null, body: method == "POST" ? new CountResponse(0) : null);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [Fact]
    public async Task Policies_LeaseWritesNeedApproved_AdminNeedsAdmin()
    {
        var body = Chans.Lease(Alice, Fast);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryLeases, Alice, body: body)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryLeases, Alice, "approved", body)).StatusCode);
        // reading and removing need only a proven key
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, ServicesRoutes.HistoryLeases, Alice)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Delete, ServicesRoutes.HistoryLeases, Alice)).StatusCode);

        var keep = Chans.Keep(Alice, Fast);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryAdminKeep, Alice, "approved", keep)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, ServicesRoutes.HistoryAdmin, Alice, "approved")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryAdminKeep, Alice, "admin", keep)).StatusCode);
    }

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
        await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryAdminKeep, Alice, "admin", Chans.Keep(Alice, Fast));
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
    public async Task Disabled_Answers503NotReady()
    {
        await using var off = await TestHost.StartAsync(enabled: false);
        var r = await off.Client.SendAsync(off.Request(HttpMethod.Post, ServicesRoutes.HistoryPage, Alice, body: new HistoryPageRequest([], 0, null, 10)));
        Assert.Equal((ServicesErrors.NotReady, 503), await ProblemAsync(r));
    }

    [Fact]
    public async Task Page_ReturnsPackets_AndRefusesADmTheCallerIsNotIn_AndAChannelWithoutACertificate()
    {
        var dm = Person.Dm(Alice, Bob);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryLeases, Alice, "approved", Chans.Lease(Alice, dm))).StatusCode);
        var ok = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryPage, Bob, body: new HistoryPageRequest([new PageConversation(dm.ToString())], 0, null, 10));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Empty((await ReadAsync<HistoryPageResponse>(ok)).Packets);

        var carol = Person.New();
        var refused = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryPage, carol, body: new HistoryPageRequest([new PageConversation(dm.ToString())], 0, null, 10));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal((ServicesErrors.Forbidden, 403), await ProblemAsync(refused));

        var noCertificate = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryPage, Bob, body: new HistoryPageRequest([new PageConversation(Fast.ToString())], 0, null, 10));
        Assert.Equal((ServicesErrors.Forbidden, 403), await ProblemAsync(noCertificate));
    }

    [Fact]
    public async Task PackedPackets_AreBase64InJson_AndComeBackByteForByte()
    {
        var ingest = _host.Services.GetRequiredService<Hosted.HistoryIngest>();
        await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryAdminKeep, Alice, "admin", Chans.Keep(Alice, Fast));
        var payload = TestEnvelope.Channel(5, 6, "LongFast", Fast.ChannelHash);
        await ingest.OnPacketAsync(new Common.Relay.RelayPacket(TestEnvelope.ChannelTopic("LongFast"), payload,
            HistoryFixture.Props(RelayProperties.SourceRadio, HistoryFixture.Epoch + 5), DateTimeOffset.UtcNow), CancellationToken.None);
        var r = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryPage, Bob, body: new HistoryPageRequest([Chans.Page(Bob, Fast)], 0, null, 10));
        var page = await ReadAsync<HistoryPageResponse>(r);
        var p = Assert.Single(page.Packets);
        Assert.Equal(payload, p.Payload);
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
        var many = Enumerable.Repeat(Chans.Page(Alice, Fast), 201).ToArray();
        var r = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryPage, Alice, body: new HistoryPageRequest(many, 0, null, 10));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Leases_ConflictsCarryTheirCodes()
    {
        await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryAdminKeep, Alice, "admin", Chans.Keep(Alice, Fast));
        var taken = Chans.Sibling(Fast);
        var r = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryLeases, Bob, "approved", Chans.Lease(Bob, taken));
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal((ServicesErrors.NameTaken, 409), await ProblemAsync(r));

        var keyless = Chans.Make("Open", []);
        var k = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryAdminKeep, Alice, "admin", new AdminKeepBody(keyless.ToString(), Alice.Key, new string('A', 88)));
        Assert.Equal((ServicesErrors.Keyless, 409), await ProblemAsync(k));

        var wrong = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryAdminKeep, Alice, "admin", Chans.Keep(Bob, Fast) with { MemberKey = Alice.Key });
        Assert.Equal((ServicesErrors.WrongKey, 400), await ProblemAsync(wrong));
    }

    [Fact]
    public async Task Leases_AddListRemoveOne_ByRoute_EvenForANameWithSpecialCharacters()
    {
        var odd = Chans.Make("a b:c%d", [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
        foreach (var c in new[] { Fast, odd })
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryLeases, Alice, "approved", Chans.Lease(Alice, c))).StatusCode);
        var list = await ReadAsync<LeaseListResponse>(await SendAsync(HttpMethod.Get, ServicesRoutes.HistoryLeases, Alice));
        Assert.Equal(2, list.Conversations.Length);

        var gone = await SendAsync(HttpMethod.Delete, ServicesRoutes.WithConversation(ServicesRoutes.HistoryLease, odd.ToString()), Alice);
        Assert.Equal(HttpStatusCode.OK, gone.StatusCode);
        Assert.Equal([Fast.ToString()], (await ReadAsync<LeaseListResponse>(await SendAsync(HttpMethod.Get, ServicesRoutes.HistoryLeases, Alice))).Conversations);
        var all = await ReadAsync<CountResponse>(await SendAsync(HttpMethod.Delete, ServicesRoutes.HistoryLeases, Alice));
        Assert.Equal(1, all.Count);
    }

    [Fact]
    public async Task Admin_KeepUnkeepPurgeClearOverview()
    {
        const string admin = "admin";
        var keep = await ReadAsync<HistoryStatus>(await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryAdminKeep, Alice, admin, Chans.Keep(Alice, Fast)));
        Assert.True(keep.Kept);
        await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryLeases, Bob, "approved", Chans.Lease(Bob, Fast));

        var overview = await ReadAsync<HistoryAdminOverview>(await SendAsync(HttpMethod.Get, ServicesRoutes.HistoryAdmin, Alice, admin));
        Assert.Equal((HistoryOptions_Default, 1, 1), (overview.MaxPackets, overview.Kept.Length, overview.Leases.Length));

        var cleared = await ReadAsync<CountResponse>(await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryAdminClearLease, Alice, admin, new AdminClearLeaseBody(Fast.ToString(), Bob.Key)));
        Assert.Equal(1, cleared.Count);
        var purge = await ReadAsync<CountResponse>(await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryAdminPurge, Alice, admin)); // no body: everything
        Assert.Equal(0, purge.Count);
        var unkept = await ReadAsync<HistoryStatus>(await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryAdminUnkeep, Alice, admin, new AdminConversationBody(Fast.ToString())));
        Assert.False(unkept.Stored);

        var bad = await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryAdminKeep, Alice, admin, new AdminKeepBody("nope", Alice.Key, "x"));
        Assert.Equal((ServicesErrors.BadRequest, 400), await ProblemAsync(bad));
    }

    private const int HistoryOptions_Default = 50_000;

    [Fact]
    public async Task Status_AnswersForTheCaller()
    {
        await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryLeases, Alice, "approved", Chans.Lease(Alice, Fast));
        var mine = await ReadAsync<HistoryStatusResponse>(await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryStatus, Alice, body: new HistoryStatusRequest([Chans.Entry(Alice, Fast)])));
        var theirs = await ReadAsync<HistoryStatusResponse>(await SendAsync(HttpMethod.Post, ServicesRoutes.HistoryStatus, Bob, body: new HistoryStatusRequest([Chans.Entry(Bob, Fast)])));
        Assert.Equal((true, true), (mine.Statuses[0].Stored, mine.Statuses[0].Mine));
        Assert.Equal((true, false), (theirs.Statuses[0].Stored, theirs.Statuses[0].Mine));
    }
}
