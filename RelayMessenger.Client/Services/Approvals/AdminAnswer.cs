using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.Approvals;

/// <summary>What an admin's list says about one service of one conversation: a request that waits, else the saved yes or no.</summary>
public sealed record AdminAnswer(PendingApproval? Request = null, ApprovalDecision? Decision = null)
{
    /// <summary>
    /// Of an admin's whole list, what is about <paramref name="what"/> in the conversation that goes by <paramref name="ids"/> (every id it has).
    /// A request that names another channel as well is not this one's: it shows on the Connection page, with what is wrong with it. A saved answer
    /// goes by its first id, which is a channel's Direct side.
    /// </summary>
    public static AdminAnswer Of(ApprovalsOverview? overview, string what, IReadOnlyCollection<string> ids) => new(
        overview?.Requests.FirstOrDefault(r => r.What == what && r.Conversations.All(ids.Contains)),
        overview?.Decisions.FirstOrDefault(d => d.What == what && d.Conversations is [var first, ..] && ids.Contains(first)));
}
