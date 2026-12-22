using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Membership;

/// <summary>
/// <see cref="MembershipRule"/> with a bounded cache of the channel certificates it already verified (a speed-up for sync,
/// status, the hub and Push, which see the same certificates again; never the source of truth). Only a pass is cached, keyed
/// by everything the rule checked, so the cache never turns a refusal into a pass. Full: the oldest entry goes first.
/// </summary>
internal sealed class Membership : IMembership
{
    /// <summary>Most verified certificates kept.</summary>
    internal const int CacheCapacity = 4096;

    private readonly Lock _gate = new();
    private readonly HashSet<(string Caller, string KeyId, string Name, string Proof)> _verified = [];
    private readonly Queue<(string, string, string, string)> _order = new();

    /// <summary>Verified certificates held now (for tests).</summary>
    internal int CachedCount
    {
        get { lock (_gate) return _verified.Count; }
    }

    public bool IsMember(ReadOnlySpan<byte> callerKey, KeyedConversationId conversation, string? proof)
    {
        if (conversation is null || conversation.IsDirect || proof is null || callerKey.Length != ChannelSignature.PublicKeyLength)
            return MembershipRule.IsMember(callerKey, conversation, proof);

        // What the certificate covers: the caller's key, the channel's key and name; and the certificate itself.
        var entry = (Convert.ToHexStringLower(callerKey), conversation.KeyId!, conversation.ChannelName!, proof);
        lock (_gate)
        {
            if (_verified.Contains(entry)) return true;
        }
        if (!MembershipRule.IsMember(callerKey, conversation, proof)) return false;
        lock (_gate)
        {
            if (_verified.Add(entry))
            {
                _order.Enqueue(entry);
                while (_order.Count > CacheCapacity) _verified.Remove(_order.Dequeue());
            }
        }
        return true;
    }
}
