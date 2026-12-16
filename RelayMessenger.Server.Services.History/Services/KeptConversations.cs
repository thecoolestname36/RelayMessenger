using Microsoft.Extensions.Logging;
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
public sealed class KeptConversations(IOptions<HistoryOptions> options, IKeepStore store, ILogger<KeptConversations> logger) : IKeptConversations
{
    public bool IsEnabled => options.Value.Enabled;

    public event Action<KeyedConversationId>? Unkept;

    public async Task<bool> IsKeptAsync(KeyedConversationId conversation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (!IsEnabled) return false;
        return (await store.GetAsync(ct).ConfigureAwait(false)).IsStored(conversation);
    }

    public async Task<IReadOnlyList<KeyedConversationId>> GetKeptDirectsAsync(uint node, CancellationToken ct = default)
    {
        if (!IsEnabled) return [];
        return (await store.GetAsync(ct).ConfigureAwait(false)).StoredDirects(node);
    }

    /// <summary>Raises <see cref="Unkept"/>; a failing subscriber never stops the others or the caller.</summary>
    internal void RaiseUnkept(KeyedConversationId conversation)
    {
        var handlers = Unkept;
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action<KeyedConversationId>>())
        {
            try { handler(conversation); }
            catch (Exception ex) { logger.LogWarning(ex, "An Unkept subscriber failed for {Conversation}.", conversation); }
        }
    }
}
