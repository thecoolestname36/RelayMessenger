using Microsoft.AspNetCore.SignalR.Client;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.RelayServices;

/// <summary><see cref="IServicesHubLink"/> over <c>Microsoft.AspNetCore.SignalR.Client</c>: the token goes in <c>access_token</c>, reconnects are automatic.</summary>
public sealed class SignalRServicesHubLink : IServicesHubLink
{
    private readonly HubConnection _hub;

    public SignalRServicesHubLink(string origin, Func<Task<string?>> token)
    {
        _hub = Configure(new HubConnectionBuilder()
            .WithUrl(origin.TrimEnd('/') + ServicesRoutes.Hub, o => o.AccessTokenProvider = token)
            .WithAutomaticReconnect(new SpreadReconnects()))
            .Build();
        _hub.On<ApprovalNews>(ServicesHub.ApprovalChanged, n => ApprovalChanged?.Invoke(n));
        _hub.On<int>(ServicesHub.AdminChanged, n => AdminChanged?.Invoke(n));
        _hub.On<string>(ServicesHub.StatusChanged, c => StatusChanged?.Invoke(c));
        _hub.Reconnected += _ => { Reconnected?.Invoke(); return Task.CompletedTask; };
        _hub.Closed += _ => { Closed?.Invoke(); return Task.CompletedTask; };
    }

    /// <summary>SignalR's own four tries (0, 2, 10 and 30 s), spread out: every app loses the hub in the same moment when Services restart.</summary>
    private sealed class SpreadReconnects : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext retry) => retry.PreviousRetryCount switch
        {
            0 => TimeSpan.FromSeconds(2 * Random.Shared.NextDouble()),
            1 => Backoff.Spread(TimeSpan.FromSeconds(4)),
            2 => Backoff.Spread(TimeSpan.FromSeconds(15)),
            3 => Backoff.Spread(TimeSpan.FromSeconds(45)),
            _ => null,
        };
    }

    /// <summary>
    /// The hub's JSON must know <see cref="ConversationProof"/>: the trimmed Release build has no reflection to find it, so the
    /// source-generated <see cref="ServicesJsonContext"/> comes first in the protocol's resolver chain.
    /// </summary>
    internal static IHubConnectionBuilder Configure(IHubConnectionBuilder builder)
        => builder.AddJsonProtocol(o => o.PayloadSerializerOptions.TypeInfoResolverChain.Insert(0, ServicesJsonContext.Default));

    public bool IsConnected => _hub.State == HubConnectionState.Connected;
    public event Action<ApprovalNews>? ApprovalChanged;
    public event Action<int>? AdminChanged;
    public event Action<string>? StatusChanged;
    public event Action? Reconnected;
    public event Action? Closed;

    public Task StartAsync(CancellationToken ct) => _hub.StartAsync(ct);

    public Task WatchAsync(ConversationProof[] conversations, CancellationToken ct)
        => _hub.InvokeAsync(ServicesHub.Watch, conversations, ct);

    public ValueTask DisposeAsync() => _hub.DisposeAsync();
}
