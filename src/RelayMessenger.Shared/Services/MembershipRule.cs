using System.Text;

namespace RelayMessenger.Shared.Services;

/// <summary>
/// The one membership rule (docs/no-server-keys-plan.md §2.2, docs/conversation-modes-plan.md §5.5), pure. Relay Services ask it through
/// <c>IMembership</c> (with a cache of certificates already verified); nothing else repeats it.
/// <list type="bullet">
/// <item>A channel's Direct side (<c>dc:</c>): <paramref name="proof"/> is the channel's member certificate for the caller's own proven
/// key (<see cref="DirectChannel.VerifyMember"/>).</item>
/// <item>A channel's Broadcast side (<c>ch:</c>): the same with the key in that id and its own label
/// (<see cref="ChannelSignature.VerifyMember"/>). One certificate is worth nothing for the other side.</item>
/// <item>The Broadcast side of a channel with no key: any proven key, because it is public, on the air and here. There is no
/// certificate. Its hash must be the name's own: with another one it would name the packets of a channel that has a key.</item>
/// <item>DM: the caller's proven key is one of the two keys in the id. No certificate.</item>
/// <item>Anything malformed: never.</item>
/// </list>
/// </summary>
public static class MembershipRule
{
    /// <summary>True when the caller, proven as <paramref name="callerKey"/> (32 bytes), is a member of <paramref name="id"/>. Never throws.</summary>
    public static bool IsMember(ReadOnlySpan<byte> callerKey, KeyedConversationId? id, string? proof)
    {
        if (id is null || callerKey.Length != ChannelSignature.PublicKeyLength) return false;
        if (id.IsMessage) return id.IncludesKey(callerKey);
        if (id.IsKeyless) return id.ChannelHash == HashOfName(id.ChannelName!);
        if (!ChannelSignature.TryDecode(proof, out var certificate)) return false;
        return id.ChannelId is { } channelId
            ? DirectChannel.VerifyMember(channelId, callerKey, certificate)
            : id.TryGetChannelKey(out var channelKey) && ChannelSignature.VerifyMember(channelKey, callerKey, id.ChannelName, certificate);
    }

    /// <summary>The firmware's channel hash when there is no key: the XOR of the name's bytes.</summary>
    private static byte HashOfName(string name)
    {
        byte hash = 0;
        foreach (var b in Encoding.UTF8.GetBytes(name)) hash ^= b;
        return hash;
    }
}
