using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Approvals;

/// <summary>
/// What an admin has approved (docs/approvals-contract.md §4). Implemented by Access from its saved answers alone, so it is there
/// also while every relay connection is down. Push asks it for <see cref="ApprovalKinds.Notifications"/>, History for
/// <see cref="ApprovalKinds.History"/>. An approval is the whole conversation's: every side of a channel that Access knows, both
/// directions of a message. One service's approval says nothing about another's.
/// </summary>
public interface IApprovals
{
    /// <summary>Whether <paramref name="what"/> (<see cref="ApprovalKinds"/>) is approved now for the conversation that has this exact id.</summary>
    Task<bool> IsApprovedAsync(string what, KeyedConversationId conversation, CancellationToken ct = default);

    /// <summary>
    /// The sides of the conversation that has this id, as <paramref name="what"/> is approved for it: a channel's Direct side, then its
    /// Broadcast side when Access knows it. Empty when it is not approved.
    /// </summary>
    Task<IReadOnlyList<KeyedConversationId>> GetSidesAsync(string what, KeyedConversationId conversation, CancellationToken ct = default);

    /// <summary>
    /// Every id <paramref name="what"/> is approved for, each side of a channel by itself. The same list instance until something
    /// changes, so a caller may keep an index made from it.
    /// </summary>
    Task<IReadOnlyList<KeyedConversationId>> GetApprovedAsync(string what, CancellationToken ct = default);

    /// <summary>The message conversations <paramref name="what"/> is approved for that name <paramref name="key"/> (an identity public key, 32 bytes).</summary>
    Task<IReadOnlyList<KeyedConversationId>> GetApprovedMessagesAsync(string what, byte[] key, CancellationToken ct = default);
}
