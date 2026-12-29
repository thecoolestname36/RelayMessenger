using System.Collections.Concurrent;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Hub;

/// <summary>Counts hub connections per identity key, at most <see cref="ServicesLimits.MaxHubConnectionsPerKey"/> (an input cap a firewall cannot apply).</summary>
internal sealed class HubConnectionLimiter
{
    private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);

    public int Max { get; init; } = ServicesLimits.MaxHubConnectionsPerKey;

    /// <summary>Tests: how many connections of <paramref name="key"/> are counted.</summary>
    internal int Count(string key) => _counts.GetValueOrDefault(key);

    public bool TryEnter(string key)
    {
        var allowed = false;
        _counts.AddOrUpdate(key, _ => { allowed = Max >= 1; return allowed ? 1 : 0; }, (_, n) => { allowed = n < Max; return allowed ? n + 1 : n; });
        if (!allowed) Release(key, onlyIfEmpty: true);
        return allowed;
    }

    public void Leave(string key) => Release(key, onlyIfEmpty: false);

    private void Release(string key, bool onlyIfEmpty)
    {
        while (_counts.TryGetValue(key, out var n))
        {
            if (onlyIfEmpty)
            {
                if (n == 0) _counts.TryRemove(new KeyValuePair<string, int>(key, 0));
                return;
            }
            var next = n - 1;
            if (next <= 0 ? _counts.TryRemove(new KeyValuePair<string, int>(key, n)) : _counts.TryUpdate(key, next, n)) return;
        }
    }
}
