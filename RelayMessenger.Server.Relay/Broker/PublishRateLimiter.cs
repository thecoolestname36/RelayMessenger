using System.Collections.Concurrent;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Relay.Settings;

namespace RelayMessenger.Server.Relay.Broker;

/// <summary>
/// Token buckets per connected client (web sessions only: device and service sessions are not limited), one for <c>msh/</c>
/// publishes and one for <c>web/</c> publishes, counted apart. A publish takes one token; a client with none left in
/// that bucket is over its limit. Buckets refill on demand (no timers), and are dropped when the client leaves.
/// </summary>
public sealed class PublishRateLimiter
{
    private sealed class Entry(TokenBucketRateLimiter limiter)
    {
        public TokenBucketRateLimiter Limiter { get; } = limiter;
        public int Tripped; // set once when the client first goes over, so it is disconnected and logged once
    }

    private readonly RateLimitOptions _options;
    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly ConcurrentDictionary<string, Entry> _directEntries = new();

    public PublishRateLimiter(IOptions<RateLimitOptions> options) => _options = options.Value;

    public bool Enabled => _options.Enabled;

    /// <summary>The rule web sessions are held to (devices have none).</summary>
    public RateLimitRule WebRule => _options.Web;

    /// <summary>The rule for <c>web/</c> publishes (Direct messages), held apart from <see cref="WebRule"/>.</summary>
    public RateLimitRule WebDirectRule => _options.WebDirect;

    /// <summary>The average interval between publishes the rule allows, in ms.</summary>
    public static long IntervalMs(RateLimitRule rule) => (long)Math.Round(1000 / Math.Max(rule.PermitsPerSecond, 0.001));

    public enum Decision { Allowed, Exceeded, ExceededFirstTime }

    /// <summary>
    /// Whether the publish is within the client's limit, and the first time a client goes over (to disconnect and log
    /// once). Empty client ids (server-injected) and logged-in devices are never limited. <paramref name="direct"/>: a <c>web/</c> publish.
    /// </summary>
    public Decision Check(string? clientId, ClientKind kind, bool direct = false)
    {
        if (!_options.Enabled || string.IsNullOrEmpty(clientId) || kind != ClientKind.Web) return Decision.Allowed;
        var entry = direct
            ? _directEntries.GetOrAdd(clientId, _ => new Entry(Create(_options.WebDirect)))
            : _entries.GetOrAdd(clientId, _ => new Entry(Create(_options.Web)));
        entry.Limiter.TryReplenish();
        if (entry.Limiter.AttemptAcquire(1).IsAcquired) return Decision.Allowed;
        return Interlocked.Exchange(ref entry.Tripped, 1) == 0 ? Decision.ExceededFirstTime : Decision.Exceeded;
    }

    public void Remove(string? clientId)
    {
        if (clientId is null) return;
        if (_entries.TryRemove(clientId, out var entry)) entry.Limiter.Dispose();
        if (_directEntries.TryRemove(clientId, out var direct)) direct.Limiter.Dispose();
    }

    private static TokenBucketRateLimiter Create(RateLimitRule rule)
    {
        var rate = Math.Max(rule.PermitsPerSecond, 0.001);
        // 1 s refills for rates of 1/s or more; otherwise one token every 1/rate seconds.
        var period = rate >= 1 ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(1 / rate);
        var perPeriod = rate >= 1 ? (int)Math.Round(rate) : 1;
        var burst = Math.Max(rule.Burst, 1);
        return new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
        {
            TokenLimit = burst,
            TokensPerPeriod = perPeriod,
            ReplenishmentPeriod = period,
            AutoReplenishment = false,
            QueueLimit = 0,
        });
    }
}
