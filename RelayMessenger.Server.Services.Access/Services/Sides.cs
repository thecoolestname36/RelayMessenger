using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Services;

/// <summary>
/// The ids that name one conversation (docs/approvals-contract.md §4), always in one order: a message alone, or a channel's Direct side
/// (<c>dc:</c>), its Broadcast side (<c>ch:</c>), or both with the Direct side first.
/// </summary>
internal static class Sides
{
    /// <summary>False for anything that is not one conversation: none, a message with something else, two sides of one kind.</summary>
    public static bool TryOrder(IReadOnlyList<KeyedConversationId> named, out IReadOnlyList<KeyedConversationId> sides)
    {
        sides = [.. named.OrderBy(IsBroadcast)];
        return named.Count == 1 || (named.Count == ServicesLimits.MaxSides && !IsBroadcast(sides[0]) && IsBroadcast(sides[1]) && !sides[0].IsMessage);
    }

    /// <summary>A channel's side on <c>msh/</c>, the one that has a name and a hash.</summary>
    public static bool IsBroadcast(KeyedConversationId id) => id.ChannelName is not null;

    /// <summary>
    /// Whether a yes to <paramref name="what"/> can be given for these sides with this number: Broadcast for a channel needs its Broadcast
    /// side, by which the relay asks, and the channel's number. Nothing else has a number.
    /// </summary>
    public static bool CanApprove(string what, IReadOnlyList<KeyedConversationId> sides, int? number)
        => what == ApprovalKinds.Broadcast && !sides[0].IsMessage
            ? sides.Any(IsBroadcast) && number is >= 0 and <= ServicesLimits.MaxChannelNumber
            : number is null;
}
