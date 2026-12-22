using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Push.Services;

namespace RelayMessenger.Server.Services.Push.Hosted;

/// <summary>Sends the queued alerts, four at a time.</summary>
public sealed class PushDispatcher(PushQueue queue, IWebPushClient client, ILogger<PushDispatcher> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken ct)
        => Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => RunAsync(ct), ct)));

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var job in queue.Reader.ReadAllAsync(ct))
            {
                try { await client.SendAsync(job, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) { log.LogWarning("A push failed: {Error}", ex.GetType().Name); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
