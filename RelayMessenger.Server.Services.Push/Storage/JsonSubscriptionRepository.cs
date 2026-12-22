using System.Text.Json;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Common.Storage;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.Push.Storage;

/// <summary><see cref="ISubscriptionRepository"/> kept in <c>subscriptions.json</c>. An unreadable file starts empty: every device registers again at its next app load.</summary>
public sealed class JsonSubscriptionRepository : MemorySubscriptionRepository
{
    private readonly string _path;

    public JsonSubscriptionRepository(string path, ILogger log, int maxSubscriptions = DefaultMaxSubscriptions) : base(maxSubscriptions)
    {
        _path = path;
        try
        {
            if (!File.Exists(path)) return;
            var read = JsonSerializer.Deserialize<List<Subscription?>>(File.ReadAllText(path), JsonSerializerOptions.Web) ?? [];
            Seed(read.Where(IsWhole).Select(s => s! with { MutedDirects = s.MutedDirects ?? [] }));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Cannot read the subscriptions in {Path}, starting with none: {Message}", path, ex.Message);
        }
    }

    private static bool IsWhole(Subscription? s)
    {
        if (s is not { Key: not null, Endpoint: not null, P256dh: not null, Auth: not null, Channels: not null }) return false;
        Span<byte> key = stackalloc byte[RelayIdentityProof.KeyLength];
        return Convert.TryFromBase64String(s.Key, key, out var length) && length == key.Length &&
               s.Channels.All(c => c is not null);
    }

    protected override void Persist(IReadOnlyList<Subscription> all) => AtomicFile.Write(_path, JsonSerializer.Serialize(all, JsonSerializerOptions.Web));
}
