using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Services;

/// <summary>
/// The ids that name one conversation (docs/approvals-contract.md §4), always in one order: a message alone, or a channel's Direct side
/// (<c>dc:</c>), with its Broadcast side (<c>ch:</c>) after it where that is known. The Direct side is always there: every member has it, and
/// it is what a channel's one answer for a service stands by. So no answer is about what radios write alone.
/// </summary>
internal static class Sides
{
    /// <summary>False for anything that is not one conversation: none, a message with something else, two sides of one kind, a Broadcast side alone.</summary>
    public static bool TryOrder(IReadOnlyList<KeyedConversationId> named, out IReadOnlyList<KeyedConversationId> sides)
    {
        sides = [.. named.OrderBy(IsBroadcast)];
        return sides switch
        {
            [var only] => !IsBroadcast(only),
            [var direct, var broadcast] => !IsBroadcast(direct) && !direct.IsMessage && IsBroadcast(broadcast),
            _ => false,
        };
    }

    /// <summary>A channel's side on <c>msh/</c>, the one that has a name and a hash.</summary>
    public static bool IsBroadcast(KeyedConversationId id) => id.ChannelName is not null;

    /// <summary>
    /// Which Broadcast side a channel has: the one that is here, else the one with the thumbprint that was named for it. Null for a message, and for a
    /// channel nobody said it of.
    /// </summary>
    public static string? ThumbprintOf(IReadOnlyList<KeyedConversationId> sides, string? named)
        => sides is [_, var broadcast] ? ChannelThumbprint.Of(broadcast) : named;

    /// <summary>A channel that is named by its Direct side alone comes with its thumbprint; with both sides, or for a message, there is none to give.</summary>
    public static bool IsThumbprintFor(IReadOnlyList<KeyedConversationId> sides, string? thumbprint)
        => sides is [{ IsMessage: false }] ? ChannelThumbprint.IsValid(thumbprint) : thumbprint is null;

    /// <summary>A Broadcast side on a key that everybody has, or on none: anybody can name it and prove it.</summary>
    public static bool IsOpen(KeyedConversationId broadcast) => broadcast.IsKeyless || PublicChannelKeys.Contains(broadcast.KeyId);

    /// <summary>
    /// Whether a yes to <paramref name="what"/> can be given for these sides with this number: Broadcast for a channel needs its Broadcast
    /// side, by which the relay asks, and the channel's number. Nothing else has a number.
    /// </summary>
    public static bool CanApprove(string what, IReadOnlyList<KeyedConversationId> sides, int? number)
        => what == ApprovalKinds.Broadcast && !sides[0].IsMessage
            ? sides.Any(IsBroadcast) && number is >= 0 and <= ServicesLimits.MaxChannelNumber
            : number is null;
}
