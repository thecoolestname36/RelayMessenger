using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Common.Approvals;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>
/// History's say in what is approved for <see cref="ApprovalKinds.History"/> (docs/approvals-contract.md §4): no to everything while there
/// is no store or it does not answer (<see cref="ServicesErrors.NotReady"/>), and to a second key on one channel bucket
/// (<see cref="ServicesErrors.NameTaken"/>), because the packets of the two could not be told apart. An approval that is gone takes what was
/// stored with it, at once. Registered always, also while History is off.
/// </summary>
/// <param name="isOn">History is on: enabled, with a store.</param>
/// <param name="cleanup">Null without a store.</param>
/// <param name="members">Null without a store.</param>
public sealed class HistoryApprovalRule(bool isOn, HistoryCleanup? cleanup, ChannelMembers? members, IHubNotifier hub, ILogger<HistoryApprovalRule> logger) : IApprovalRule
{
    public async Task<string?> CheckAsync(string what, IReadOnlyList<KeyedConversationId> sides, IReadOnlyList<KeyedConversationId> approved, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sides);
        ArgumentNullException.ThrowIfNull(approved);
        if (what != ApprovalKinds.History) return null;
        if (!isOn || cleanup is null) return ServicesErrors.NotReady;

        // Only a channel's Broadcast side has a bucket that another id may have too: its name and hash, whatever the key.
        if (sides.Any(side => approved.Concat(sides).Any(other => other != side && other.Bucket == side.Bucket))) return ServicesErrors.NameTaken;
        return await cleanup.IsReadyForAsync(NotOwned(sides, approved), ct).ConfigureAwait(false) ? null : ServicesErrors.NotReady;
    }

    public async Task OnGoneAsync(string what, IReadOnlyList<KeyedConversationId> sides, IReadOnlyList<KeyedConversationId> approved, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sides);
        ArgumentNullException.ThrowIfNull(approved);
        if (what != ApprovalKinds.History || cleanup is null) return;
        members?.Forget(sides);
        await cleanup.DeleteAsync(NotOwned(sides, approved)).ConfigureAwait(false);
        await hub.TellAsync(sides, logger).ConfigureAwait(false);
    }

    /// <summary>The buckets of these sides that nothing else approved owns: another message conversation may share the node pair.</summary>
    private static HashSet<ConversationId> NotOwned(IReadOnlyList<KeyedConversationId> sides, IReadOnlyList<KeyedConversationId> approved)
    {
        var others = new HistoryIndex(approved);
        return [.. sides.SelectMany(HistoryIndex.BucketsOf).Where(b => !others.Owns(b))];
    }
}
