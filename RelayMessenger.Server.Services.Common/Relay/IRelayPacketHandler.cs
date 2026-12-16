namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>
/// What a module's relay connection (<see cref="RelayConnectionExtensions.AddRelayConnection{THandler}"/>) delivers to it.
/// The connection only subscribes: a service account cannot publish, and nothing in Services publishes (radio safety).
/// Calls for one connection come one at a time, in order.
/// </summary>
public interface IRelayPacketHandler
{
    /// <summary>The topic filters to subscribe (e.g. <c>msh/#</c>); renewed on every connect.</summary>
    IReadOnlyList<string> TopicFilters { get; }

    Task OnPacketAsync(RelayPacket packet, CancellationToken ct);

    /// <summary>After every CONNACK and SUBACK.</summary>
    Task OnConnectedAsync(RelayConnected connected, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// The relay answered a ping sent at <paramref name="at"/>, with no packet arriving around it: everything it sent before
    /// then has been delivered (only with a ping interval; never reported while packets are arriving, which say it themselves).
    /// </summary>
    Task OnAliveAsync(DateTimeOffset at, CancellationToken ct) => Task.CompletedTask;

    /// <summary>The link was lost; packets until the next <see cref="OnConnectedAsync"/> are not seen (logged as a gap).</summary>
    Task OnDisconnectedAsync(DateTimeOffset at, CancellationToken ct) => Task.CompletedTask;
}
