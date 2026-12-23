using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.History.Services;

namespace RelayMessenger.Server.Services.History.Hosted;

/// <summary>
/// Calls <see cref="IHistoryService.TidyAsync"/> until the store has deleted what is not approved (left from before this start, or from
/// a deletion it did not answer).
/// </summary>
public sealed class HistoryTidy(IHistoryService history, TimeProvider time, ILogger<HistoryTidy> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(6); // longer than RemoteHistoryRepository.RetryAfter

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            do
            {
                try { await history.TidyAsync(stoppingToken).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Could not tidy the store."); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
