using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Server.Services.Push.Services;
using RelayMessenger.Server.Services.Push.Storage;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.UnitTests;

/// <summary>Channel push leases: who may add one, what the sealed upload must satisfy, and when the key is forgotten.</summary>
public sealed class PushLeaseTests : IAsyncLifetime
{
    private readonly TestBrowser _anna = new("https://fcm.googleapis.com/fcm/send/anna");
    private readonly TestBrowser _bert = new("https://fcm.googleapis.com/fcm/send/bert");
    private PushHost _host = null!;

    public async Task InitializeAsync() => _host = await PushHost.StartAsync();

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private static async Task<string> CodeOf(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<ProblemDetails>())!.Extensions[ServicesErrors.CodeExtension]!.ToString()!;

    private static async Task<T> Body<T>(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<T>(ServicesJson.Options))!;
    }

    [Fact]
    public async Task PushLease_RequiresTrust()
    {
        var hiking = TestChannel.Hiking;
        _host.Keep(hiking.Id);
        var body = _host.Lease(_anna, hiking.IdText, hiking.Psk);

        Assert.Equal(HttpStatusCode.Unauthorized, (await _host.As().PostAsJsonAsync(ServicesRoutes.PushLeases, body, ServicesJson.Options)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _host.As(_anna).PostAsJsonAsync(ServicesRoutes.PushLeases, body, ServicesJson.Options)).StatusCode); // proven, not trusted
        Assert.Empty(await _host.Leases.GetAllAsync());

        _host.Trust(_anna);
        var status = await Body<PushLeaseStatus>(await _host.As(_anna).PostAsJsonAsync(ServicesRoutes.PushLeases, body, ServicesJson.Options));
        Assert.Equal(new PushLeaseStatus(hiking.IdText, true, true, false), status);

        // Reading my leases needs only a proven identity; removing a channel for everyone needs trust.
        var list = await Body<LeaseListResponse>(await _host.As(_anna).GetAsync(ServicesRoutes.PushLeases));
        Assert.Equal([hiking.IdText], list.Conversations);
        var delete = ServicesRoutes.WithConversation(ServicesRoutes.PushLease, hiking.IdText);
        Assert.Equal(HttpStatusCode.Forbidden, (await _host.As(_bert).DeleteAsync(delete)).StatusCode);
        Assert.Single(await _host.Leases.GetAllAsync());
    }

    [Fact]
    public async Task AKeyUploadedAsTheLastKeeperLeaves_IsNotStored()
    {
        var hiking = TestChannel.Hiking;
        _host.Trust(_anna);
        // Kept when the upload arrives, no longer kept by the time it may write: the drop that an unkeep causes came first.
        var asked = 0;
        _host.KeptMock.Setup(k => k.IsKeptAsync(It.IsAny<KeyedConversationId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Interlocked.Increment(ref asked) == 1);

        var response = await _host.PostLeaseAsync(_anna, hiking);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(ServicesErrors.NotKept, await CodeOf(response));
        Assert.Null(await _host.Leases.GetKeyAsync(hiking.IdText));
        Assert.Empty(await _host.Leases.GetByConversationAsync(hiking.IdText));
    }

    /// <summary>Storage as a database behaves: a cancelled token stops a call. The caller goes away as soon as something was changed.</summary>
    internal class CallerGoesAway : DispatchProxy
    {
        private IPushLeaseRepository _inner = null!;
        private CancellationTokenSource _caller = null!;

        public static IPushLeaseRepository Around(IPushLeaseRepository inner, CancellationTokenSource caller)
        {
            var proxy = Create<IPushLeaseRepository, CallerGoesAway>();
            ((CallerGoesAway)(object)proxy)._inner = inner;
            ((CallerGoesAway)(object)proxy)._caller = caller;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            ((CancellationToken)args![^1]!).ThrowIfCancellationRequested();
            var result = method!.Invoke(_inner, args);
            if (!method.Name.StartsWith("Get", StringComparison.Ordinal) && !method.Name.StartsWith("Count", StringComparison.Ordinal)) _caller.Cancel();
            return result;
        }
    }

    [Theory]
    [InlineData("leave")]
    [InlineData("off for everyone")]
    [InlineData("admin clears")]
    [InlineData("unkept")]
    [InlineData("revoked")]
    [InlineData("upload")]
    public async Task AChange_WhoseCallerGoesAway_StillRunsToItsEnd(string change)
    {
        // Half a change leaves a channel's key behind with no lease on it, or a lease without its key.
        var hiking = TestChannel.Hiking;
        _host.Trust(_anna);
        _host.Keep(hiking.Id);
        if (change != "upload") await _host.EnableAsync(_anna, hiking);
        using var caller = new CancellationTokenSource();
        var told = 0;
        _host.Hub.Setup(h => h.StatusChangedAsync(hiking.Id, It.IsAny<CancellationToken>()))
            .Returns((KeyedConversationId _, CancellationToken ct) => { ct.ThrowIfCancellationRequested(); told++; return Task.CompletedTask; });
        var service = new PushLeaseService(CallerGoesAway.Around(_host.Leases, caller), _host.Subscriptions, _host.KeptMock.Object, _host.Challenges,
            _host.Hub.Object, _host.Clock, NullLogger<PushLeaseService>.Instance);

        Task run = change switch
        {
            "leave" => service.RemoveAllOfAsync(_anna.Key, caller.Token),
            "off for everyone" => service.RemoveForEveryoneAsync(hiking.IdText, _anna.Key, caller.Token),
            "admin clears" => service.AdminClearAsync(new AdminClearLeaseBody(hiking.IdText), caller.Token),
            "unkept" => service.OnUnkeptAsync(hiking.Id, caller.Token),
            "revoked" => service.OnRevokedAsync(_anna.Key, caller.Token),
            _ => service.AddAsync(_host.Lease(_anna, hiking.IdText, hiking.Psk), _anna.Key, caller.Token),
        };
        await run;

        Assert.True(caller.IsCancellationRequested);
        var uploaded = change == "upload";
        Assert.Equal(uploaded ? 1 : 0, (await _host.Leases.GetByConversationAsync(hiking.IdText)).Count);
        Assert.Equal(uploaded ? hiking.Expanded : null, await _host.Leases.GetKeyAsync(hiking.IdText));
        Assert.Equal(1, told);
    }

    [Fact]
    public async Task APushLease_NeedsTheChannelsHistoryKept_AndAChannelNotADm()
    {
        var hiking = TestChannel.Hiking;
        _host.Trust(_anna);
        var response = await _host.PostLeaseAsync(_anna, hiking);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(ServicesErrors.NotKept, await CodeOf(response));

        var dm = KeyedConversationId.Direct(_anna.Node, _bert.Node).ToString();
        _host.Keep(dm);
        var direct = await _host.As(_anna).PostAsJsonAsync(ServicesRoutes.PushLeases, _host.Lease(_anna, dm, [1]), ServicesJson.Options);
        Assert.Equal(HttpStatusCode.BadRequest, direct.StatusCode);
        var junk = await _host.As(_anna).PostAsJsonAsync(ServicesRoutes.PushLeases, _host.Lease(_anna, "ch:1:abc:old-form", [1]), ServicesJson.Options);
        Assert.Equal(HttpStatusCode.BadRequest, junk.StatusCode);
    }

    [Fact]
    public async Task KeylessChannel_CannotBeKeptOrLeased()
    {
        // Push half: a lease on a channel with no encryption is refused, however it is asked.
        var open = TestChannel.Open;
        _host.Trust(_anna);
        var keylessId = KeyedConversationId.ForChannel(open.Name, []);
        Assert.True(keylessId.IsKeyless);
        _host.Keep(keylessId); // even if something kept it
        var asKeyless = await _host.As(_anna).PostAsJsonAsync(ServicesRoutes.PushLeases, _host.Lease(_anna, keylessId.ToString(), [0]), ServicesJson.Options);
        Assert.Equal(HttpStatusCode.Conflict, asKeyless.StatusCode);
        Assert.Equal(ServicesErrors.Keyless, await CodeOf(asKeyless));

        // A 0x00 key sealed under a normal-looking id of that channel.
        var disguised = TestChannel.Hiking;
        _host.Keep(disguised.Id);
        var zero = await _host.As(_anna).PostAsJsonAsync(ServicesRoutes.PushLeases, _host.Lease(_anna, disguised.IdText, [0]), ServicesJson.Options);
        Assert.Equal(HttpStatusCode.Conflict, zero.StatusCode);
        Assert.Equal(ServicesErrors.Keyless, await CodeOf(zero));
        Assert.Empty(await _host.Leases.GetAllAsync());
        Assert.Null(await _host.Leases.GetKeyAsync(keylessId.ToString()));

        // Its packets (the radio's form: the bytes in `encrypted`, not encrypted) never alert.
        var data = new Meshtastic.Protobufs.Data { Portnum = Meshtastic.Protobufs.PortNum.TextMessageApp, Payload = Google.Protobuf.ByteString.CopyFromUtf8("hello") };
        var packet = new Meshtastic.Protobufs.MeshPacket { From = 0x0BADCAFE, To = uint.MaxValue, Id = 1, Channel = (uint)System.Text.Encoding.UTF8.GetBytes(open.Name).Aggregate(0, (h, b) => h ^ b), Encrypted = Google.Protobuf.ByteString.CopyFrom(Google.Protobuf.MessageExtensions.ToByteArray(data)) };
        var envelope = new Meshtastic.Protobufs.ServiceEnvelope { Packet = packet, ChannelId = open.Name, GatewayId = "!0000aaaa" };
        Assert.Empty(await _host.FeedAsync(Mesh.Packet(Mesh.Topic(open.Name), Google.Protobuf.MessageExtensions.ToByteArray(envelope))));
    }

    [Fact]
    public async Task ChannelKey_UploadIsSealed_AndBoundToUploaderAndChannel()
    {
        var hiking = TestChannel.Hiking;
        var medium = TestChannel.MediumFast;
        await _host.EnableAsync(_bert, medium); // keeps medium too
        _host.Keep(hiking.Id);
        _host.Trust(_anna);
        async Task<HttpResponseMessage> Post(PushLeaseBody body, TestBrowser? as_ = null) => await _host.As(as_ ?? _anna).PostAsJsonAsync(ServicesRoutes.PushLeases, body, ServicesJson.Options);

        var good = _host.Lease(_anna, hiking.IdText, hiking.Psk);
        // The PSK never travels in the clear: the box is not the PSK, and sending the PSK as the box does not open.
        Assert.DoesNotContain(Convert.ToBase64String(hiking.Psk), good.SealedPsk);
        var plain = good with { SealedPsk = Convert.ToBase64String(hiking.Psk) };
        Assert.Equal(ServicesErrors.WrongKey, await CodeOf(await Post(plain)));
        // Bound to the channel: the same box under another conversation id does not open.
        _host.Keep(medium.Id);
        Assert.Equal(ServicesErrors.WrongKey, await CodeOf(await Post(good with { Conversation = medium.IdText })));
        // Bound to the uploader: another approved user cannot replay it.
        _host.Trust(_bert);
        Assert.Equal(ServicesErrors.WrongKey, await CodeOf(await Post(good, _bert)));
        // Bound to the challenge it was sealed for.
        Assert.Equal(ServicesErrors.WrongKey, await CodeOf(await Post(good with { ChallengeId = _host.NewChallenge().Id })));
        // A changed box or client key.
        var box = Convert.FromBase64String(good.SealedPsk);
        box[^1] ^= 1;
        Assert.Equal(ServicesErrors.WrongKey, await CodeOf(await Post(good with { SealedPsk = Convert.ToBase64String(box) })));
        Assert.Equal(ServicesErrors.WrongKey, await CodeOf(await Post(good with { ClientPublicKey = Convert.ToBase64String(new byte[32]) })));
        Assert.Equal(ServicesErrors.WrongKey, await CodeOf(await Post(good with { ClientPublicKey = "!!" })));
        // An expired challenge is its own code.
        var stale = _host.NewChallenge();
        var staleBody = _host.Lease(_anna, hiking.IdText, hiking.Psk, stale);
        _host.Challenges.Expire(stale.Id);
        Assert.Equal(ServicesErrors.ChallengeExpired, await CodeOf(await Post(staleBody)));
        Assert.Null(await _host.Leases.GetKeyAsync(hiking.IdText));

        Assert.Equal(HttpStatusCode.OK, (await Post(good)).StatusCode);
        Assert.Equal(hiking.Expanded, await _host.Leases.GetKeyAsync(hiking.IdText));
    }

    [Fact]
    public async Task ABoxForAnotherKeyOrHash_IsWrongKey()
    {
        var hiking = TestChannel.Hiking;
        _host.Keep(hiking.Id);
        _host.Trust(_anna);
        // Another PSK sealed under Hiking's id: its hash and key id differ.
        var other = _host.Lease(_anna, hiking.IdText, new byte[16].Select((_, i) => (byte)(i + 1)).ToArray());
        var response = await _host.As(_anna).PostAsJsonAsync(ServicesRoutes.PushLeases, other, ServicesJson.Options);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(ServicesErrors.WrongKey, await CodeOf(response));
        // The right hash but another key id (the id names a key the box does not hold).
        var sameHashDifferentId = KeyedConversationId.Channel(hiking.Name, hiking.Id.ChannelHash, new string('0', 16));
        _host.Keep(sameHashDifferentId);
        var wrongId = await _host.As(_anna).PostAsJsonAsync(ServicesRoutes.PushLeases, _host.Lease(_anna, sameHashDifferentId.ToString(), hiking.Psk), ServicesJson.Options);
        Assert.Equal(ServicesErrors.WrongKey, await CodeOf(wrongId));
        // A PSK of an odd length cannot even be sealed; one that is not a PSK at all does not pass.
        Assert.Empty(await _host.Leases.GetAllAsync());
    }

    [Fact]
    public async Task ChannelKey_IsNeverReturnedOrLogged()
    {
        var hiking = TestChannel.Hiking;
        var medium = TestChannel.MediumFast;
        var admin = new TestBrowser("https://fcm.googleapis.com/fcm/send/admin");
        _host.Trust(admin, TrustLevel.Admin);
        await _host.EnableAsync(_anna, hiking);
        await _host.EnableAsync(_anna, medium);
        Assert.True((await _host.SubscribeAsync(_bert, hiking, medium)).IsSuccessStatusCode);

        var responses = new List<string>();
        async Task Collect(HttpResponseMessage response) => responses.Add(await response.Content.ReadAsStringAsync());
        await Collect(await _host.PostLeaseAsync(_anna, hiking));
        await Collect(await _host.As(_anna).GetAsync(ServicesRoutes.PushLeases));
        await Collect(await _host.As(admin).GetAsync(ServicesRoutes.PushAdmin));
        var c = _host.NewChallenge();
        await Collect(await _host.As(_bert).PostAsJsonAsync(ServicesRoutes.PushCheck, new PushCheckBody(c.Id, [_host.Entry(c, _bert, hiking)]), ServicesJson.Options));
        await Collect(await _host.SubscribeAsync(_bert, hiking, medium));
        await Collect(await _host.PostLeaseAsync(_anna, new TestChannel("Hiking", [1]))); // a refusal
        await _host.FeedAsync(Mesh.Text(hiking));

        foreach (var key in new[] { hiking, medium })
        foreach (var secret in new[] { Convert.ToBase64String(key.Psk), Convert.ToBase64String(key.Expanded), Convert.ToHexString(key.Expanded), Convert.ToHexStringLower(key.Expanded) })
        {
            Assert.DoesNotContain(responses, r => r.Contains(secret, StringComparison.Ordinal));
            Assert.DoesNotContain(_host.Logs.Messages, m => m.Contains(secret, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task LastLeaseRemoved_ForgetsTheKey()
    {
        var hiking = TestChannel.Hiking;
        await _host.EnableAsync(_anna, hiking);
        await _host.EnableAsync(_bert, hiking);
        Assert.Equal(2, (await _host.Leases.GetByConversationAsync(hiking.IdText)).Count);

        var removed = await Body<CountResponse>(await _host.As(_anna).DeleteAsync(ServicesRoutes.PushLeases));
        Assert.Equal(1, removed.Count);
        Assert.NotNull(await _host.Leases.GetKeyAsync(hiking.IdText)); // bert still holds one

        Assert.Equal(1, (await Body<CountResponse>(await _host.As(_bert).DeleteAsync(ServicesRoutes.PushLeases))).Count);
        Assert.Null(await _host.Leases.GetKeyAsync(hiking.IdText));
        Assert.Empty(await _host.FeedAsync(Mesh.Text(hiking)));
        Assert.Equal(0, (await Body<CountResponse>(await _host.As(_bert).DeleteAsync(ServicesRoutes.PushLeases))).Count);
    }

    [Fact]
    public async Task DeletingAChannel_TurnsItOffForEveryone_AndAnAdminCanClearLeases()
    {
        var hiking = TestChannel.Hiking;
        var admin = new TestBrowser("https://fcm.googleapis.com/fcm/send/admin");
        _host.Trust(admin, TrustLevel.Admin);
        await _host.EnableAsync(_anna, hiking);
        await _host.EnableAsync(_bert, hiking);

        var overview = await Body<PushAdminOverview>(await _host.As(admin).GetAsync(ServicesRoutes.PushAdmin));
        Assert.Equal(2, overview.Leases.Length);
        Assert.Contains(overview.Leases, l => l.Owner == "!" + _anna.Node.ToString("x8") && l.OwnerKey == _anna.Key);

        var clear = await Body<CountResponse>(await _host.As(admin).PostAsJsonAsync(ServicesRoutes.PushAdminClearLease, new AdminClearLeaseBody(hiking.IdText, _anna.Key), ServicesJson.Options));
        Assert.Equal(1, clear.Count);
        Assert.NotNull(await _host.Leases.GetKeyAsync(hiking.IdText));
        Assert.Equal(HttpStatusCode.Forbidden, (await _host.As(_anna).PostAsJsonAsync(ServicesRoutes.PushAdminClearLease, new AdminClearLeaseBody(hiking.IdText), ServicesJson.Options)).StatusCode);

        var status = await Body<PushLeaseStatus>(await _host.As(_bert).DeleteAsync(ServicesRoutes.WithConversation(ServicesRoutes.PushLease, hiking.IdText)));
        Assert.False(status.Enabled);
        Assert.False(status.Mine);
        Assert.Empty(await _host.Leases.GetAllAsync());
        Assert.Null(await _host.Leases.GetKeyAsync(hiking.IdText));
        _host.Hub.Verify(h => h.StatusChangedAsync(hiking.Id, It.IsAny<CancellationToken>()), Times.AtLeast(3));

        Assert.Equal(HttpStatusCode.BadRequest, (await _host.As(_bert).DeleteAsync(ServicesRoutes.WithConversation(ServicesRoutes.PushLease, "junk"))).StatusCode);
    }

    [Fact]
    public async Task AnIdentity_HasAtMostMaxPushLeases()
    {
        _host.Trust(_anna);
        for (var i = 0; i < ServicesLimits.MaxPushLeasesPerIdentity; i++)
        {
            var channel = new TestChannel($"Chan{i}", TestChannel.Hiking.Psk);
            _host.Keep(channel.Id);
            Assert.Equal(HttpStatusCode.OK, (await _host.PostLeaseAsync(_anna, channel)).StatusCode);
        }
        var extra = new TestChannel("OneTooMany", TestChannel.Hiking.Psk);
        _host.Keep(extra.Id);
        var refused = await _host.PostLeaseAsync(_anna, extra);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Null(await _host.Leases.GetKeyAsync(extra.IdText));
        // Repeating a lease it already has is fine.
        Assert.Equal(HttpStatusCode.OK, (await _host.PostLeaseAsync(_anna, new TestChannel("Chan0", TestChannel.Hiking.Psk))).StatusCode);
    }
}
