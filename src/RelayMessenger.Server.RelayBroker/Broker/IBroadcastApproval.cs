namespace RelayMessenger.Server.RelayBroker.Broker;

/// <summary>What Relay Services says about one packet of a web app. Only <see cref="Allowed"/> passes it on.</summary>
public enum BroadcastVerdict
{
    /// <summary>Relay Services gave no answer, whatever the reason. No answer is a no.</summary>
    NoAnswer = 0,

    /// <summary>No admin has approved this channel or conversation for Broadcast.</summary>
    NotApproved = 1,

    Allowed = 2,
}

/// <summary>
/// The question a relay that has Relay Services registered asks before it passes on what a web app sends on <c>msh/</c>
/// (docs/approvals-contract.md §2, §3). One packet, one question: the relay keeps no answer. A relay alone has none of this.
/// Neither method throws, and both answer within a bounded time.
/// </summary>
public interface IBroadcastApproval
{
    /// <summary>
    /// May a packet on this channel's topic pass, to everyone or to one node? <paramref name="channel"/> and <paramref name="hash"/>
    /// are what the envelope says in the clear.
    /// </summary>
    Task<BroadcastVerdict> ForChannelAsync(string channel, byte hash, CancellationToken cancellationToken);

    /// <summary>
    /// May a sealed message to one person pass? <paramref name="provenKey"/> is the public key the session proved at its login, never
    /// anything the packet claims. <paramref name="to"/> is the recipient's node: a Meshtastic packet names it by nothing else.
    /// </summary>
    Task<BroadcastVerdict> ForMessageAsync(ReadOnlyMemory<byte> provenKey, uint to, CancellationToken cancellationToken);
}
