using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Push.Options;
using RelayMessenger.Server.Services.Push.Services;

namespace RelayMessenger.Server.Services.Push.Hosted;

/// <summary>At startup logs the VAPID public key and its contact, so an operator can check what browsers will be given.</summary>
public sealed class PushStartup(Vapid vapid, IOptions<PushOptions> options, ILogger<PushStartup> log) : IHostedService
{
    public Task StartAsync(CancellationToken ct)
    {
        log.LogInformation("VAPID public key: {PublicKey} (contact {Subject})", vapid.PublicKey, options.Value.VapidSubject);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
