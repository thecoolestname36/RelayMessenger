using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Server.Services.History.Storage.Remote;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Store;

/// <summary>
/// The packets of Relay Services' History module, in memory: one call per <see cref="IHistoryRepository"/> method, so History
/// works the same with its own memory and with this. Who may read, and what is kept, is History's business, not decided here.
/// </summary>
public static class HistoryEndpoints
{
    /// <summary>The setting for the most packets kept (<c>History:MaxPackets</c>); when reached, one goes for each new one, untrusted first.</summary>
    public const string MaxPacketsKey = "History:MaxPackets";
    public const int DefaultMaxPackets = 50_000;

    public static IServiceCollection AddHistoryStore(this IServiceCollection services, IConfiguration configuration)
    {
        var maxPackets = configuration.GetValue(MaxPacketsKey, DefaultMaxPackets);
        if (maxPackets < 1) throw new InvalidOperationException($"{MaxPacketsKey} must be at least 1.");
        return services.AddSingleton<IHistoryRepository>(new MemoryHistoryRepository(maxPackets));
    }

    public static void MapHistoryStore(this IEndpointRouteBuilder app)
    {
        app.MapPost(StoreHistoryRoutes.Packets, async (StoreAddRequest request, IHistoryRepository history, CancellationToken ct) =>
            request.Packet is not { Topic: not null, Payload: not null } packet || !ConversationId.TryParse(packet.Bucket, out var bucket)
                || request.Readers?.Any(string.IsNullOrEmpty) == true
                ? Results.BadRequest()
                : Results.Ok(new StoreAddResponse(await history.AddAsync(
                    new StoredPacket(packet.Topic, packet.Payload, packet.RelayTimeMs, packet.From, packet.Id, bucket, packet.Trusted, packet.SenderKey), request.Readers, ct))));

        app.MapPost(StoreHistoryRoutes.Cursors, async (StoreCursorsRequest request, IHistoryRepository history, CancellationToken ct) =>
        {
            if (string.IsNullOrEmpty(request.Key) || request.Moves is null) return Results.BadRequest();
            var moves = new List<CursorMove>(request.Moves.Length);
            foreach (var move in request.Moves)
            {
                if (move is null || !ConversationId.TryParse(move.Bucket, out var bucket)) return Results.BadRequest();
                moves.Add(new CursorMove(bucket, move.UpToMs));
            }
            return Results.Ok(new StoreCountResponse(await history.SetCursorsAsync(request.Key, moves, ct)));
        });

        app.MapPost(StoreHistoryRoutes.Page, async (StorePageRequest request, IHistoryRepository history, CancellationToken ct) =>
        {
            if (request.Sources is null || request.Limit < 1) return Results.BadRequest();
            var sources = new List<PageSource>(request.Sources.Length);
            foreach (var source in request.Sources)
            {
                if (source is null || !ConversationId.TryParse(source.Bucket, out var bucket)) return Results.BadRequest();
                sources.Add(new PageSource(bucket, source.AfterMs));
            }
            var page = await history.GetPageAsync(sources, request.BeforeMs, request.Limit, ct);
            return Results.Ok(new StorePageResponse(page.Packets.Select(RemoteHistoryRepository.ToWire).ToArray(), page.More));
        });

        app.MapPost(StoreHistoryRoutes.Purge, async (StorePurgeRequest request, IHistoryRepository history, CancellationToken ct) =>
        {
            ConversationId? bucket = null;
            if (!request.Everything && !ConversationId.TryParse(request.Bucket, out bucket)) return Results.BadRequest();
            return Results.Ok(new StoreCountResponse(await history.PurgeAsync(bucket, ct)));
        });

        app.MapGet(StoreHistoryRoutes.Usage, async (IHistoryRepository history, CancellationToken ct) =>
        {
            var usage = await history.GetUsageAsync(ct);
            return new StoreUsageResponse(usage.Total, usage.MaxPackets,
                usage.Buckets.Select(b => new StoreBucketUsage(b.Bucket.ToString(), b.Packets, b.Untrusted, b.OldestMs, b.NewestMs)).ToArray());
        });

        app.MapGet(StoreHistoryRoutes.Newest, async (IHistoryRepository history, CancellationToken ct) =>
            new StoreNewestResponse(await history.GetNewestRelayTimeAsync(ct)));

        app.MapPut(StoreHistoryRoutes.Epoch, async (StoreEpochRequest request, IHistoryRepository history, CancellationToken ct) =>
            new StoreEpochResponse(await history.GetOrSetEpochAsync(request.CandidateMs, ct)));
    }
}
