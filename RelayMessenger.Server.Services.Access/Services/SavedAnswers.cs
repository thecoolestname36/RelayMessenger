using RelayMessenger.Server.Services.Access.Storage;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Services;

/// <summary>
/// One state of the admins' saved answers with its indexes, immutable: <see cref="ApprovalBook"/> makes a new one for every change, so
/// whoever reads sees one state. Conversations are told apart by their whole ids. Only the relay's question goes by a channel's name and
/// hash, because a packet has nothing else.
/// <para>
/// <b>One conversation has one answer for a service</b>, a yes or a no, and it holds for all of it: both directions of a message, every side of
/// a channel that is known. Its Direct side is in every answer about a channel (<see cref="Sides"/>).
/// </para>
/// <para>
/// <b>Which sides are one channel</b> follows from what is approved: an approved answer that has both sides pairs them, for every service.
/// A mere request or a no never does, so nobody ties somebody else's channel to a side by asking. The pair lasts as long as anything is
/// approved for it; once an admin has taken everything back, nothing rests on it any more.
/// </para>
/// <para>
/// Before the server knows a channel's second side it has its <b>thumbprint</b> (<see cref="ChannelThumbprint"/>), from the request that was approved, the
/// same for every service. Any other side is another channel's.
/// </para>
/// </summary>
internal sealed class SavedAnswers
{
    private readonly Dictionary<(string What, KeyedConversationId Id), Decision> _byId = [];
    private readonly Dictionary<string, IReadOnlyList<KeyedConversationId>> _approved;
    private readonly Dictionary<KeyedConversationId, KeyedConversationId> _otherSide = [];
    private readonly Dictionary<KeyedConversationId, string> _thumbprints = [];
    private readonly HashSet<(string Name, byte Hash)> _broadcastChannels;

    public SavedAnswers(IReadOnlyList<Decision> decisions)
    {
        Decisions = decisions;
        foreach (var decision in decisions)
        {
            foreach (var id in decision.Sides) _byId[(decision.What, id)] = decision;
            if (decision is { Approved: true, Sides: [var direct, var broadcast] })
            {
                _otherSide[direct] = broadcast;
                _otherSide[broadcast] = direct;
            }
            if (decision.Approved && Sides.ThumbprintOf(decision.Sides, decision.Thumbprint) is { } thumbprint) _thumbprints[decision.Sides[0]] = thumbprint;
        }
        _approved = ApprovalKinds.All.ToDictionary(what => what,
            what => (IReadOnlyList<KeyedConversationId>)[.. decisions.Where(d => d.Approved && d.What == what).SelectMany(d => d.Sides)]);
        _broadcastChannels = [.. Approved(ApprovalKinds.Broadcast).Where(Sides.IsBroadcast).Select(id => (id.ChannelName!, id.ChannelHash))];
    }

    /// <summary>The list this was made from.</summary>
    public IReadOnlyList<Decision> Decisions { get; }

    // ---- Asking ----

    /// <summary>The approval that holds for exactly this id; null without one.</summary>
    public Decision? ApprovalOf(string what, KeyedConversationId id) => _byId.GetValueOrDefault((what, id)) is { Approved: true } yes ? yes : null;

    /// <summary>The saved answer of one sort, a yes or a no, for the conversation that has this id, on whichever of its sides it stands.</summary>
    public Decision? AnswerFor(string what, KeyedConversationId id, bool approved)
        => SidesOf([id]).Select(side => _byId.GetValueOrDefault((what, side))).FirstOrDefault(d => d?.Approved == approved);

    /// <summary>True when one approval holds for all of these sides, and for this node number: asking for them again changes nothing.</summary>
    public bool IsApproved(string what, IReadOnlyList<KeyedConversationId> sides, PeerNode? peerNode = null)
        => ApprovalOf(what, sides[0]) is { } yes && sides.All(yes.Sides.Contains) && (peerNode is null || yes.PeerNodes?.Contains(peerNode) == true);

    /// <summary>What a yes to this request approves of node numbers: what is approved for the message already, with this one in place of the earlier one for its key.</summary>
    public IReadOnlyList<PeerNode>? PeerNodesWith(string what, KeyedConversationId id, PeerNode? named)
    {
        var approved = ApprovalOf(what, id)?.PeerNodes;
        return named is null ? approved : [.. (approved ?? []).Where(p => p.Key != named.Key), named];
    }

    /// <summary>Every id the service is approved for, each side by itself. One list instance for the life of this state.</summary>
    public IReadOnlyList<KeyedConversationId> Approved(string what) => _approved.GetValueOrDefault(what, []);

    /// <summary>These sides, and the other side of a channel that was named by one of them (Direct first).</summary>
    public IReadOnlyList<KeyedConversationId> SidesOf(IReadOnlyList<KeyedConversationId> named)
    {
        if (named.Count != 1 || !_otherSide.TryGetValue(named[0], out var other)) return named;
        return Sides.IsBroadcast(named[0]) ? [other, named[0]] : [named[0], other];
    }

    // ---- The relay's question (docs/approvals-contract.md §3) ----

    /// <summary>May a web app's packet on this channel's topic be on <c>msh/</c>? The channel alone decides, also for a packet to one node.</summary>
    public bool MayBroadcast(string channel, byte hash) => _broadcastChannels.Contains((channel, hash));

    /// <summary>May a sealed message of the session that proved <paramref name="from"/> go to the node <paramref name="to"/>?</summary>
    public bool MayBroadcast(byte[] from, uint to)
        => Approved(ApprovalKinds.Broadcast).Any(id => id.PeerOf(from) is { } peer && IsRecipient(ApprovalOf(ApprovalKinds.Broadcast, id)!, peer, to));

    /// <summary>
    /// Whether <paramref name="to"/> is the other person of an approved message, whose key is <paramref name="peer"/>: the number of that key, or
    /// the one approved for that key. Both hold, so an approval outlives a radio's update to firmware 2.8, when its number becomes the key's.
    /// A Meshtastic packet names its recipient by nothing else. The one place that compares it.
    /// </summary>
    private static bool IsRecipient(Decision yes, byte[] peer, uint to)
        => MeshNodeNumber.FromPublicKey(peer) == to || yes.PeerNodes?.Contains(new PeerNode(Convert.ToHexStringLower(peer), to)) == true;

    // ---- One channel, two sides ----

    /// <summary>
    /// The Broadcast side that stands in the way when these two sides are to be one channel: the one the Direct side has already, or the
    /// one named, when another channel has it. Null when nothing does.
    /// </summary>
    public KeyedConversationId? TakenSide(IReadOnlyList<KeyedConversationId> sides)
    {
        if (sides is not [var direct, var broadcast]) return null;
        if (_otherSide.TryGetValue(direct, out var first) && first != broadcast) return first;
        return _otherSide.TryGetValue(broadcast, out var owner) && owner != direct ? broadcast : null;
    }

    /// <summary>Which Broadcast side this channel, named by its Direct side, has by what is approved of it; null when nothing says so.</summary>
    public string? ThumbprintOf(KeyedConversationId direct) => _thumbprints.GetValueOrDefault(direct);

    /// <summary>The other services whose approval grows when these two sides become one channel, because an approval is the whole channel's.</summary>
    public IEnumerable<string> Growing(string what, IReadOnlyList<KeyedConversationId> sides)
        => sides.Count < 2 ? [] : ApprovalKinds.All.Where(other => other != what && ApprovalOf(other, sides[0]) is { } yes && !yes.Sides.Contains(sides[1]));

    // ---- Changing: each gives the list to save ----

    /// <summary>
    /// With this answer in place of what was saved for its sides, and with what grows by it. A yes also says of every service's approval which
    /// other side the channel has: there is one thumbprint for a channel.
    /// </summary>
    public IReadOnlyList<Decision> With(Decision answer)
    {
        List<Decision> next = [.. Without(Decisions, answer), answer];
        if (!answer.Approved || answer.Sides[0].IsMessage) return next;
        foreach (var other in ApprovalKinds.All.Where(what => what != answer.What).Select(what => ApprovalOf(what, answer.Sides[0])).OfType<Decision>().ToArray())
        {
            if (other.Sides.Count >= answer.Sides.Count && other.Thumbprint == answer.Thumbprint) continue;
            var same = other with { Sides = answer.Sides.Count > other.Sides.Count ? answer.Sides : other.Sides, Thumbprint = answer.Thumbprint };
            next = [.. Without(next, same), same];
        }
        return next;
    }

    /// <summary>Without this answer.</summary>
    public IReadOnlyList<Decision> Without(Decision answer) => [.. Without(Decisions, answer)];

    /// <summary>
    /// Without what is said about the sides of <paramref name="answer"/>. Another channel's no that named one of them stays for its own Direct
    /// side; nothing stays for a Broadcast side alone.
    /// </summary>
    private static IEnumerable<Decision> Without(IReadOnlyList<Decision> decisions, Decision answer)
        => decisions.Select(d => d.What == answer.What ? d with { Sides = [.. d.Sides.Except(answer.Sides)] } : d).Where(d => d.Sides.Count > 0 && !Sides.IsBroadcast(d.Sides[0]));
}
