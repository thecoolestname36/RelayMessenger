using System.Net;
using System.Text;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Server.Services.History.Storage.Remote;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Store.UnitTests;

public sealed class RemoteOutageTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Now.UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private sealed class Handler(Func<CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return answer(ct);
        }
    }

    private static HttpResponseMessage Ok(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static RemoteHistoryRepository Repository(Handler handler, Clock? clock = null, TimeSpan? timeout = null)
        => new(new HttpClient(handler) { BaseAddress = new Uri("http://store"), Timeout = timeout ?? TimeSpan.FromSeconds(5) }, null, clock);

    [Fact]
    public async Task AStoreThatIsDown_IsNotAskedAgainForAMoment_AndThenIs()
    {
        var down = true;
        var handler = new Handler(_ => down ? throw new HttpRequestException("refused") : Task.FromResult(Ok("""{"newestMs":5}""")));
        var clock = new Clock();
        var r = Repository(handler, clock);
        await Assert.ThrowsAsync<StoreUnavailableException>(() => r.GetNewestRelayTimeAsync());
        await Assert.ThrowsAsync<StoreUnavailableException>(() => r.GetNewestRelayTimeAsync());
        Assert.Equal(1, handler.Calls);

        down = false;
        clock.Now += RemoteHistoryRepository.RetryAfter;
        Assert.Equal(5, await r.GetNewestRelayTimeAsync());
        Assert.Equal(5, await r.GetNewestRelayTimeAsync());
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task ASlowStore_IsUnavailable_ButACallersOwnCancellationIsNot()
    {
        var handler = new Handler(async ct => { await Task.Delay(Timeout.Infinite, ct); return Ok("{}"); });
        await Assert.ThrowsAsync<StoreUnavailableException>(() => Repository(handler, timeout: TimeSpan.FromMilliseconds(50)).GetUsageAsync());

        var r = Repository(handler);
        using var gone = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r.GetUsageAsync(gone.Token));
        using var goneToo = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r.GetUsageAsync(goneToo.Token)); // and the store is not taken for down
    }

    [Theory]
    [InlineData("null")]
    [InlineData("<html>")]
    [InlineData("""{"total":1,"buckets":[{"bucket":"nonsense"}]}""")]
    public async Task ANonsenseAnswer_IsUnavailable(string body)
        => await Assert.ThrowsAsync<StoreUnavailableException>(() => Repository(new Handler(_ => Task.FromResult(Ok(body)))).GetUsageAsync());

    /// <summary>A member whose time is not known is never served as if it had always been there.</summary>
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"joinedMs":[]}""")]
    [InlineData("""{"joinedMs":[5]}""")]
    [InlineData("""{"joinedMs":[5,6,7]}""")]
    public async Task AnAnswerThatLeavesOutWhenAMemberJoined_IsUnavailable(string body)
        => await Assert.ThrowsAsync<StoreUnavailableException>(() => Repository(new Handler(_ => Task.FromResult(Ok(body))))
            .JoinAsync("A", [ConversationId.Channel("LongFast", 8), ConversationId.Channel("Hiking", 61)], 5));
}
