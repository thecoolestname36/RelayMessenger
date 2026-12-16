using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Hub;

/// <summary>
/// Sends the hub's nudges (<see cref="ServicesHub"/>) without a module touching the hub type. Implemented by Common. The hub
/// never carries packets.
/// </summary>
public interface IHubNotifier
{
    /// <summary><see cref="ServicesHub.AccessChanged"/> to the key's group.</summary>
    Task AccessChangedAsync(string key, CancellationToken ct = default);

    /// <summary><see cref="ServicesHub.AdminChanged"/> to <see cref="ServicesHub.AdminsGroup"/>.</summary>
    Task AdminChangedAsync(int pendingRequests, CancellationToken ct = default);

    /// <summary><see cref="ServicesHub.StatusChanged"/> to the conversation's group.</summary>
    Task StatusChangedAsync(KeyedConversationId conversation, CancellationToken ct = default);
}
