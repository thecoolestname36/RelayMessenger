using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Storage;

/// <summary>
/// An admin's saved answer (docs/approvals-contract.md §4): a yes (<paramref name="Approved"/>) or a no that blocks, for one service
/// (<paramref name="What"/>, <see cref="ApprovalKinds"/>) and one conversation. <paramref name="Sides"/>: a message, or the sides of a
/// channel it holds for, Direct first (<see cref="Services.Sides"/>). <paramref name="By"/>: the admin's node; <paramref name="AtMs"/>: when
/// (Unix ms). <paramref name="Number"/>: the channel number of a Broadcast request. <paramref name="PeerNodes"/>: for a
/// message's Broadcast, the node numbers that hold beside those of its two keys, at most one for each key. <paramref name="Thumbprint"/>: for a channel
/// whose Broadcast side is not known yet, which one it is (<see cref="ChannelThumbprint"/>); null in an answer from before 2026-12-28. A no keeps
/// all three as they were asked for, so that an admin can still turn it into a yes.
/// </summary>
internal sealed record Decision(string What, IReadOnlyList<KeyedConversationId> Sides, bool Approved, string By, long AtMs, int? Number = null,
    IReadOnlyList<PeerNode>? PeerNodes = null, string? Thumbprint = null);
