using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Membership;

/// <summary>
/// Who is a member of a conversation (docs/no-server-keys-plan.md §2.2): what History, Access, the hub and Push ask before
/// they act for a caller. The rule is <see cref="MembershipRule"/>; no module repeats it. Registered by
/// <see cref="MembershipExtensions.AddMembership"/>.
/// </summary>
public interface IMembership
{
    /// <summary>
    /// True when the caller, proven as <paramref name="callerKey"/> (its token's key, 32 bytes), is a member of
    /// <paramref name="conversation"/>: for one side of a channel <paramref name="proof"/> is that side's member certificate (base64), for
    /// a DM the key is one of the two; the Broadcast side of a channel with no key takes any caller. False for anything malformed; never throws.
    /// </summary>
    bool IsMember(ReadOnlySpan<byte> callerKey, KeyedConversationId conversation, string? proof);
}
