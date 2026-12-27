using RelayMessenger.Server.Services.Common.Approvals;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>
/// What an admin has approved for history (<see cref="IApprovals"/>), which is what is stored. History keeps no list of its own: this
/// asks every time, and only the index of the answer is kept, for as long as the answer is the same.
/// </summary>
public sealed class ApprovedHistory(IApprovals approvals)
{
    private sealed record Indexed(IReadOnlyList<KeyedConversationId> Source, HistoryIndex Index);

    private volatile Indexed? _last;

    /// <summary>What is approved now: the same instance until that changes.</summary>
    public async Task<HistoryIndex> GetAsync(CancellationToken ct = default)
    {
        var ids = await approvals.GetApprovedAsync(ApprovalKinds.History, ct).ConfigureAwait(false);
        if (_last is { } last && ReferenceEquals(last.Source, ids)) return last.Index;
        var index = new HistoryIndex(ids);
        _last = new Indexed(ids, index);
        return index;
    }

    /// <summary>The channel this side is one of, by its Direct side, which names it (<see cref="ChannelMembers"/>); null once its history is not approved.</summary>
    public async Task<KeyedConversationId?> ChannelOfAsync(KeyedConversationId side, CancellationToken ct = default)
        => (await approvals.GetSidesAsync(ApprovalKinds.History, side, ct).ConfigureAwait(false)).FirstOrDefault(s => s.ChannelId is not null);
}
