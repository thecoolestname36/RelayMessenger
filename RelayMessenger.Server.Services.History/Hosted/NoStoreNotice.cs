using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace RelayMessenger.Server.Services.History.Hosted;

/// <summary>Says once, at the start, that there is no history because there is no store. That is no error.</summary>
internal sealed class NoStoreNotice(ILogger<NoStoreNotice> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("History is off: there is no store (Store:Url is empty). Nothing is stored, and its routes answer 404.");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
