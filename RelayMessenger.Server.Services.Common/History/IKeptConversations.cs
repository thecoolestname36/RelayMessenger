using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.History;

/// <summary>
/// Which conversations History keeps (a lease or an admin keep). Implemented by History; used by Push, for which a chat is
/// push-enabled only while it is kept (checked at send time, so a missed event cannot keep it on).
/// </summary>
public interface IKeptConversations
{
    /// <summary>False when <c>History:Enabled</c> is false: Push then offers and alerts nothing but keeps its leases and keys.</summary>
    bool IsEnabled { get; }

    /// <summary>Kept now, for this exact <c>(name, hash, keyId)</c> or DM.</summary>
    Task<bool> IsKeptAsync(KeyedConversationId conversation, CancellationToken ct = default);

    /// <summary>Every kept DM that includes <paramref name="node"/>.</summary>
    Task<IReadOnlyList<KeyedConversationId>> GetKeptDirectsAsync(uint node, CancellationToken ct = default);

    /// <summary>Raised after the last keeper of a conversation went (unkeep, lease removed, revoke, admin clear).</summary>
    event Action<KeyedConversationId>? Unkept;
}
