using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Storage;

/// <summary>
/// An admin's saved answer (docs/approvals-contract.md §4): a yes (<paramref name="Approved"/>) or a no that blocks, for one service
/// (<paramref name="What"/>, <see cref="ApprovalKinds"/>) and one conversation. <paramref name="Sides"/>: a message, or the sides of a
/// channel it holds for, Direct first (<see cref="Services.Sides"/>). <paramref name="By"/>: the admin's node; <paramref name="AtMs"/>: when
/// (Unix ms). <paramref name="Number"/>: the channel number of a Broadcast request. <paramref name="PeerNodes"/>: for a
/// message's Broadcast, the node numbers that hold beside those of its two keys, at most one for each key. A no keeps both as they were asked
/// for, so that an admin can still turn it into a yes.
/// </summary>
internal sealed record Decision(string What, IReadOnlyList<KeyedConversationId> Sides, bool Approved, string By, long AtMs, int? Number = null,
    IReadOnlyList<PeerNode>? PeerNodes = null);
