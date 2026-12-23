using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Options;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>
/// Push's relay ingest (<c>AddRelayConnection&lt;PushIngestHandler&gt;("push", "Push:Relay")</c>): subscribes the channel and PKI
/// topics of the region and the texts on <c>web/</c> of every scope, and hands each packet to <see cref="Alerts"/>. It only reads: a service account cannot publish.
/// </summary>
public sealed class PushIngestHandler(IOptions<ServicesOptions> services, Alerts alerts, ILogger<PushIngestHandler> log) : IRelayPacketHandler
{
    // Every channel and PKI topic of the region and the texts on web/; Alerts picks the packets a proven web session sent.
    public IReadOnlyList<string> TopicFilters { get; } =
        [$"msh/{services.Value.Region}/2/e/#", .. WebTopic.Scopes.Select(scope => WebTopic.ServiceFilter(scope, WebTopic.Text))];

    public async Task OnPacketAsync(RelayPacket packet, CancellationToken ct)
    {
        try { await alerts.OnPacketAsync(packet, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { log.LogWarning("Packet skipped: {Error}", ex.GetType().Name); }
    }
}
