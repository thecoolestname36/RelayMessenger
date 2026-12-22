namespace RelayMessenger.Shared.Services;

/// <summary>
/// The one membership rule (docs/no-server-keys-plan.md §2.2), pure. Relay Services ask it through <c>IMembership</c>
/// (with a cache of certificates already verified); nothing else repeats it.
/// <list type="bullet">
/// <item>Channel: the id's key is a valid public key and <paramref name="proof"/> is the channel key's member certificate for
/// the caller's own proven key (<see cref="ChannelSignature.VerifyMember"/>).</item>
/// <item>DM: the caller's proven key is one of the two keys in the id. No certificate.</item>
/// <item>Keyless channel, or anything malformed: never.</item>
/// </list>
/// </summary>
public static class MembershipRule
{
    /// <summary>True when the caller, proven as <paramref name="callerKey"/> (32 bytes), is a member of <paramref name="id"/>. Never throws.</summary>
    public static bool IsMember(ReadOnlySpan<byte> callerKey, KeyedConversationId? id, string? proof)
    {
        if (id is null || callerKey.Length != ChannelSignature.PublicKeyLength) return false;
        if (id.IsDirect) return id.IncludesKey(callerKey);
        return id.TryGetChannelKey(out var channelKey)
               && ChannelSignature.TryDecode(proof, out var certificate)
               && ChannelSignature.VerifyMember(channelKey, callerKey, id.ChannelName, certificate);
    }
}
