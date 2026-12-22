using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Push.Services;

namespace RelayMessenger.Server.Services.Push.Hosted;

/// <summary>
/// Sends the queued alerts, four at a time. One that a push service cannot take now waits outside the queue and is tried
/// again, so a service that is down holds up no other; after <see cref="MaxAttempts"/> tries or <see cref="MaxAge"/> it is dropped.
/// </summary>
public sealed class PushDispatcher(PushQueue queue, IWebPushClient client, TimeProvider time, ILogger<PushDispatcher> log) : BackgroundService
{
    public const int MaxAttempts = 4;

    /// <summary>An alert older than this is no news any more.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    /// <summary>The most alerts waiting for another try.</summary>
    private const int MaxWaiting = 1_000;

    /// <summary>The wait before the second try when the push service names none; it doubles from there.</summary>
    internal TimeSpan FirstWait { get; set; } = TimeSpan.FromSeconds(5);

    private int _waiting;

    protected override Task ExecuteAsync(CancellationToken ct)
        => Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => RunAsync(ct), ct)));

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var job in queue.Reader.ReadAllAsync(ct))
            {
                if (time.GetElapsedTime(job.At) > MaxAge) continue;
                try
                {
                    if (await client.SendAsync(job, ct) is { } asked) TryAgainLater(job, asked, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) { log.LogWarning("A push failed: {Error}", ex.GetType().Name); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void TryAgainLater(PushJob job, TimeSpan asked, CancellationToken ct)
    {
        var wait = asked > TimeSpan.Zero ? asked : FirstWait * (1 << (job.Attempt - 1));
        wait += wait * Random.Shared.NextDouble() * 0.2; // not every alert of an outage at one moment
        if (job.Attempt >= MaxAttempts || time.GetElapsedTime(job.At) + wait > MaxAge || Volatile.Read(ref _waiting) >= MaxWaiting)
        {
            log.LogWarning("A push was given up after {Attempts} attempt(s).", job.Attempt);
            return;
        }
        Interlocked.Increment(ref _waiting);
        _ = WaitAsync();

        async Task WaitAsync()
        {
            try
            {
                await Task.Delay(wait, time, ct);
                queue.Writer.TryWrite(job with { Attempt = job.Attempt + 1 });
            }
            catch (OperationCanceledException) { }
            finally { Interlocked.Decrement(ref _waiting); }
        }
    }
}
