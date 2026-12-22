using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.History;

/// <summary>
/// Which conversations History keeps (a lease or an admin keep). Implemented by History; used by Push, for which a chat
/// notifies only while it is kept (checked at send time, so nothing has to follow a change).
/// </summary>
public interface IKeptConversations
{
    /// <summary>False when <c>History:Enabled</c> is false: Push then offers and alerts nothing.</summary>
    bool IsEnabled { get; }

    /// <summary>Kept now, for this exact <c>(name, hash, keyId)</c> or DM.</summary>
    Task<bool> IsKeptAsync(KeyedConversationId conversation, CancellationToken ct = default);

    /// <summary>Every kept DM that names <paramref name="key"/> (an identity public key, 32 bytes).</summary>
    Task<IReadOnlyList<KeyedConversationId>> GetKeptDirectsAsync(byte[] key, CancellationToken ct = default);
}
