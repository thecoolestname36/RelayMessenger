using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Approvals;

/// <summary>
/// The say of the module that owns a service (docs/approvals-contract.md §4), one of many: Access asks each before a yes is given and
/// tells each when one is gone. Access hands over what is approved, so a rule never has to ask <see cref="IApprovals"/> back. History:
/// no to everything without a store and to a second key on one channel bucket; what was stored goes when its approval goes.
/// </summary>
public interface IApprovalRule
{
    /// <summary>
    /// Null when nothing speaks against approving <paramref name="what"/> (<see cref="ApprovalKinds"/>) for a conversation with these
    /// <paramref name="sides"/>; else the <see cref="ServicesErrors"/> code of the refusal. Also asked when a channel that is approved
    /// already gains a side. <paramref name="approved"/>: every other id <paramref name="what"/> is approved for.
    /// </summary>
    Task<string?> CheckAsync(string what, IReadOnlyList<KeyedConversationId> sides, IReadOnlyList<KeyedConversationId> approved, CancellationToken ct = default);

    /// <summary>
    /// The approval of <paramref name="what"/> for the conversation with these <paramref name="sides"/> was taken back or ended.
    /// <paramref name="approved"/>: every id <paramref name="what"/> is still approved for.
    /// </summary>
    Task OnGoneAsync(string what, IReadOnlyList<KeyedConversationId> sides, IReadOnlyList<KeyedConversationId> approved, CancellationToken ct = default);
}
