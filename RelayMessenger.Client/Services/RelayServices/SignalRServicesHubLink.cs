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
            .WithAutomaticReconnect())
            .Build();
        _hub.On(ServicesHub.AccessChanged, () => AccessChanged?.Invoke());
        _hub.On<int>(ServicesHub.AdminChanged, n => AdminChanged?.Invoke(n));
        _hub.On<string>(ServicesHub.StatusChanged, c => StatusChanged?.Invoke(c));
        _hub.Reconnected += _ => { Reconnected?.Invoke(); return Task.CompletedTask; };
        _hub.Closed += _ => { Closed?.Invoke(); return Task.CompletedTask; };
    }

    /// <summary>
    /// The hub's JSON must know <see cref="ConversationProof"/>: the trimmed Release build has no reflection to find it, so the
    /// source-generated <see cref="ServicesJsonContext"/> comes first in the protocol's resolver chain.
    /// </summary>
    internal static IHubConnectionBuilder Configure(IHubConnectionBuilder builder)
        => builder.AddJsonProtocol(o => o.PayloadSerializerOptions.TypeInfoResolverChain.Insert(0, ServicesJsonContext.Default));

    public bool IsConnected => _hub.State == HubConnectionState.Connected;
    public event Action? AccessChanged;
    public event Action<int>? AdminChanged;
    public event Action<string>? StatusChanged;
    public event Action? Reconnected;
    public event Action? Closed;

    public Task StartAsync(CancellationToken ct) => _hub.StartAsync(ct);

    public Task WatchAsync(ConversationProof[] conversations, CancellationToken ct)
        => _hub.InvokeAsync(ServicesHub.Watch, conversations, ct);

    public ValueTask DisposeAsync() => _hub.DisposeAsync();
}
