using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.History;
using RelayMessenger.Server.Services.History.Options;
using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>
/// <see cref="IKeptConversations"/> for Push. Always registered: with <c>History:Enabled</c> false it says
/// <see cref="IsEnabled"/> false and keeps nothing.
/// </summary>
public sealed class KeptConversations(IOptions<HistoryOptions> options, IKeepStore store) : IKeptConversations
{
    public bool IsEnabled => options.Value.Enabled;

    public async Task<bool> IsKeptAsync(KeyedConversationId conversation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (!IsEnabled) return false;
        return (await store.GetAsync(ct).ConfigureAwait(false)).IsStored(conversation);
    }

    public async Task<IReadOnlyList<KeyedConversationId>> GetKeptDirectsAsync(byte[] key, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!IsEnabled) return [];
        return (await store.GetAsync(ct).ConfigureAwait(false)).StoredDirects(key);
    }
}
