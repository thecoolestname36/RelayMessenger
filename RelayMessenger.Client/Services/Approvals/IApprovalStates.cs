using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.Approvals;

/// <summary>How far one service (<see cref="ApprovalKinds"/>) is approved for one conversation, as this app knows it.</summary>
public enum ApprovalState
{
    None,
    Pending,
    Approved,
    /// <summary>An admin said no, or took the approval back. Asking again is possible.</summary>
    Denied,
    /// <summary>Relay Services has never told this device.</summary>
    Unknown,
}

/// <summary>
/// What an admin has approved for this device's conversations (docs/approvals-contract.md §4), kept up to date from Relay Services. The last
/// answer goes on counting while Relay Services is down, also after a reload: the relay is what enforces an approval, and its refusal is what
/// the user is told. Nothing here asks for anything by itself.
/// </summary>
public interface IApprovalStates
{
    /// <summary>
    /// <paramref name="what"/>: one of <see cref="ApprovalKinds"/>. <see cref="ApprovalState.Approved"/> for a message's Broadcast only while
    /// the approval covers the node number the app would write to: a radio before firmware 2.8 has one that does not follow from its key.
    /// </summary>
    ApprovalState Get(string what, ConversationKey conversation);

    /// <summary>The channel's number, from its approval for Broadcast; null without one.</summary>
    int? NumberOf(ConversationKey channel);

    /// <summary>
    /// Asks an admin, or approves at once when the user is one. <paramref name="number"/>: the channel number the user selected, for a channel's
    /// Broadcast and nothing else. Throws <see cref="InvalidOperationException"/> with a text for the user when it could not be asked.
    /// </summary>
    Task AskAsync(string what, ConversationKey conversation, int? number = null, CancellationToken ct = default);

    /// <summary>Raised when anything above may answer otherwise.</summary>
    event Action? Changed;
}
