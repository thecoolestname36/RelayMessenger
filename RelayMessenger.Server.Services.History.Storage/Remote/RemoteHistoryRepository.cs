using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.History.Storage.Remote;

/// <summary>
/// <see cref="IHistoryRepository"/> over the store's HTTP API (docs/store-plan.md): the packets live in
/// another process, so Relay Services can restart without losing them. Any failure to get an answer is a
/// <see cref="StoreUnavailableException"/>; after one, calls fail at once for <see cref="RetryAfter"/> so that a
/// store that is down does not hold up every packet for a connect timeout.
/// </summary>
public sealed class RemoteHistoryRepository : IHistoryRepository
{
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private long _failedAt = NotFailed; // a timestamp: this machine's clock can be set
    private const long NotFailed = long.MinValue;

    /// <param name="http">Its <see cref="HttpClient.BaseAddress"/> is the store; a short timeout is the caller's to set.</param>
    /// <param name="key">The store's shared secret (<c>Store:Key</c> there); empty when the store asks for none.</param>
    public RemoteHistoryRepository(HttpClient http, string? key, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (http.BaseAddress is null) throw new ArgumentException("The store's address is missing.", nameof(http));
        _http = http;
        _time = time ?? TimeProvider.System;
        if (!string.IsNullOrEmpty(key)) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    public async Task<bool> AddAsync(StoredPacket packet, IReadOnlyList<string>? readers = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(packet);
        var request = new StoreAddRequest(StorePacket.Of(packet), readers is { Count: > 0 } ? readers.ToArray() : null);
        return (await PostAsync<StoreAddRequest, StoreAddResponse>(StoreHistoryRoutes.Packets, request, ct).ConfigureAwait(false)).Added;
    }

    public async Task<int> SetCursorsAsync(string key, IReadOnlyList<CursorMove> moves, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(moves);
        var request = new StoreCursorsRequest(key, moves.Select(m => new StoreCursorMove(m.Bucket.ToString(), m.UpToMs)).ToArray());
        return (await PostAsync<StoreCursorsRequest, StoreCountResponse>(StoreHistoryRoutes.Cursors, request, ct).ConfigureAwait(false)).Count;
    }

    public async Task<IReadOnlyList<long>> JoinAsync(string key, IReadOnlyList<ConversationId> buckets, long nowMs, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(buckets);
        var request = new StoreJoinRequest(key, buckets.Select(b => b.ToString()).ToArray(), nowMs);
        var joined = (await PostAsync<StoreJoinRequest, StoreJoinResponse>(StoreHistoryRoutes.Joined, request, ct).ConfigureAwait(false)).JoinedMs;
        // Never guess: without its time a member would be served what was there before it.
        return joined?.Length == buckets.Count ? joined : throw new StoreUnavailableException("The store did not say when a member joined.");
    }

    public async Task<PageResult> GetPageAsync(IReadOnlyList<PageSource> sources, long? beforeMs, int limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
        var request = new StorePageRequest(sources.Select(s => new StorePageSource(s.Bucket.ToString(), s.AfterMs)).ToArray(), beforeMs, limit);
        var page = await PostAsync<StorePageRequest, StorePageResponse>(StoreHistoryRoutes.Page, request, ct).ConfigureAwait(false);
        return new PageResult((page.Packets ?? []).Select(FromWire).ToArray(), page.More);
    }

    public async Task<int> PurgeAsync(ConversationId? bucket, CancellationToken ct = default)
        => (await PostAsync<StorePurgeRequest, StoreCountResponse>(StoreHistoryRoutes.Purge, new StorePurgeRequest(bucket?.ToString(), Everything: bucket is null), ct).ConfigureAwait(false)).Count;

    public async Task<int> ForgetAsync(ConversationId bucket, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(bucket);
        return (await PostAsync<StoreForgetRequest, StoreCountResponse>(StoreHistoryRoutes.Forget, new StoreForgetRequest(bucket.ToString()), ct).ConfigureAwait(false)).Count;
    }

    public async Task<HistoryUsage> GetUsageAsync(CancellationToken ct = default)
    {
        var usage = await SendAsync<StoreUsageResponse>(() => _http.GetAsync(StoreHistoryRoutes.Usage, ct), ct).ConfigureAwait(false);
        var buckets = (usage.Buckets ?? []).Select(b => new BucketUsage(Bucket(b.Bucket), b.Packets, b.Unproven, b.OldestMs, b.NewestMs)).ToArray();
        return new HistoryUsage(usage.Total, usage.MaxPackets, buckets);
    }

    public async Task<long?> GetNewestRelayTimeAsync(CancellationToken ct = default)
        => (await SendAsync<StoreNewestResponse>(() => _http.GetAsync(StoreHistoryRoutes.Newest, ct), ct).ConfigureAwait(false)).NewestMs;

    public async Task<long> GetOrSetEpochAsync(long candidateMs, CancellationToken ct = default)
        => (await SendAsync<StoreEpochResponse>(() => _http.PutAsJsonAsync(StoreHistoryRoutes.Epoch, new StoreEpochRequest(candidateMs), Json, ct), ct).ConfigureAwait(false)).EpochMs;

    private static StoredPacket FromWire(StorePacket p) => new(p.Topic, p.Payload, p.RelayTimeMs, p.From, p.Id, Bucket(p.Bucket), p.Proven, p.SenderKey);

    private static ConversationId Bucket(string? text)
        => ConversationId.TryParse(text, out var id) ? id : throw new StoreUnavailableException("The store named a bucket that does not parse.");

    private Task<TResponse> PostAsync<TRequest, TResponse>(string route, TRequest body, CancellationToken ct) where TResponse : class
        => SendAsync<TResponse>(() => _http.PostAsJsonAsync(route, body, Json, ct), ct);

    private async Task<T> SendAsync<T>(Func<Task<HttpResponseMessage>> send, CancellationToken ct) where T : class
    {
        var failedAt = Interlocked.Read(ref _failedAt);
        if (failedAt != NotFailed && _time.GetElapsedTime(failedAt) < RetryAfter)
            throw new StoreUnavailableException("The store did not answer a moment ago; not asked again yet.");
        try
        {
            using var response = await send().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new StoreUnavailableException($"The store answered {(int)response.StatusCode}.");
            var value = await response.Content.ReadFromJsonAsync<T>(Json, ct).ConfigureAwait(false)
                ?? throw new StoreUnavailableException("The store answered nothing.");
            Interlocked.Exchange(ref _failedAt, NotFailed);
            return value;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            Interlocked.Exchange(ref _failedAt, _time.GetTimestamp());
            throw new StoreUnavailableException("The store cannot be reached.", ex);
        }
    }
}
