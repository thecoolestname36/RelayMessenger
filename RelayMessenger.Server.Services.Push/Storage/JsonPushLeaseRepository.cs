using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace RelayMessenger.Server.Services.Push.Storage;

/// <summary>
/// <see cref="IPushLeaseRepository"/> kept in <c>push.json</c> (owner-only file: it holds channel keys). An unreadable file
/// starts empty (logged without its content): whoever enabled notifications uploads the key again.
/// </summary>
public sealed class JsonPushLeaseRepository : MemoryPushLeaseRepository
{
    private sealed record Document(PushLease[] Leases, ChannelKeyEntry[] Keys);

    private readonly string _path;

    public JsonPushLeaseRepository(string path, ILogger log)
    {
        _path = path;
        try
        {
            if (!File.Exists(path)) return;
            var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(path), JsonSerializerOptions.Web);
            Seed((document?.Leases ?? []).Where(l => l is { Conversation: not null, OwnerKey: not null }),
                (document?.Keys ?? []).Where(k => k is { Conversation: not null, Key: not null }));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Cannot read the push leases in {Path}, starting with none: {Error}", path, ex.GetType().Name);
        }
    }

    protected override void Persist(IReadOnlyList<PushLease> leases, IReadOnlyDictionary<string, byte[]> keys)
        => AtomicFile.Write(_path, JsonSerializer.Serialize(
            new Document([.. leases], [.. keys.Select(k => new ChannelKeyEntry(k.Key, k.Value))]), JsonSerializerOptions.Web));
}
