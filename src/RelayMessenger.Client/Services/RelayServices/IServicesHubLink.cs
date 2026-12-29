using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.RelayServices;

/// <summary>The SignalR hub of Relay Services as <see cref="RelayServicesClient"/> uses it (a seam for tests). The hub only nudges; packets never travel on it.</summary>
public interface IServicesHubLink : IAsyncDisposable
{
    bool IsConnected { get; }
    event Action<ApprovalNews>? ApprovalChanged;
    event Action<int>? AdminChanged;
    event Action<string>? StatusChanged;

    /// <summary>The hub reconnected by itself (after <see cref="StartAsync"/> succeeded once).</summary>
    event Action? Reconnected;

    /// <summary>The hub is gone and will not reconnect by itself.</summary>
    event Action? Closed;

    /// <summary>Connects; throws when Services cannot be reached.</summary>
    Task StartAsync(CancellationToken ct);

    Task WatchAsync(ConversationProof[] conversations, CancellationToken ct);
}
