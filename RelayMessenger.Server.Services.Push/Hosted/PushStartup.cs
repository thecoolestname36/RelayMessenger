using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.History;
using RelayMessenger.Server.Services.Push.Options;
using RelayMessenger.Server.Services.Push.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Hosted;

/// <summary>
/// At startup drops the push leases of channels no longer kept (in case an event was missed; nothing while History is
/// disabled), then follows <see cref="IKeptConversations.Unkept"/>: the last keeper going ends a channel's notifications.
/// </summary>
public sealed class PushStartup(IPushLeaseService leases, IKeptConversations kept, Vapid vapid, IOptions<PushOptions> options,
    ILogger<PushStartup> log) : IHostedService
{
    private readonly Action<KeyedConversationId> _onUnkept = conversation => _ = Task.Run(async () =>
    {
        try { await leases.OnUnkeptAsync(conversation); }
        catch (Exception ex) { log.LogWarning("Dropping the push leases of an unkept channel failed: {Error}", ex.GetType().Name); }
    });

    public async Task StartAsync(CancellationToken ct)
    {
        log.LogInformation("VAPID public key: {PublicKey} (contact {Subject})", vapid.PublicKey, options.Value.VapidSubject);
        kept.Unkept += _onUnkept;
        await leases.PruneUnkeptAsync(ct);
    }

    public Task StopAsync(CancellationToken ct)
    {
        kept.Unkept -= _onUnkept;
        return Task.CompletedTask;
    }
}
