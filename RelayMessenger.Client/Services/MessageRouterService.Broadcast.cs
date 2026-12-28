using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>Why nothing can be written to a person right now (<see cref="MessageRouterService.BlockOf"/>); the words are <see cref="SendBlockText"/>'s.</summary>
public enum SendBlock
{
    None,
    /// <summary>Their public key is not known, so nothing can be sealed for them.</summary>
    NoKey,
    /// <summary>The conversation is on Broadcast, this relay asks for an approval, and there is none.</summary>
    NotApproved,
    /// <summary>
    /// Their radio does not have our key, so it could not open the message, and there is no channel to tell it: one it was heard on, where
    /// the user sends on Broadcast.
    /// </summary>
    DoesNotKnowUs,
}

// Where the user may send on the air, and what happens when the relay refuses (docs/conversation-modes-plan.md §4.2 to §4.5).
// RADIO SAFETY: what is asked here before a packet is built, MeshGate asks again before it leaves.
public sealed partial class MessageRouterService
{
    private readonly IApprovalStates? _approvals;
    private readonly BroadcastRule _rule;

    /// <summary>
    /// Whether what the user sends there goes on the air: they chose Broadcast there and, on a relay that asks for it, an admin has approved
    /// it. Where not, nothing is built for <c>msh/</c>, neither what the user does nor an answer of the app's own.
    /// </summary>
    public bool SendsOnBroadcast(ConversationKey conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        return _rule.Judge(conversation, _mqtt.BroadcastNeedsApproval) == MeshPass.Allowed;
    }

    private bool SendsBroadcastOn(string channel) => SendsOnBroadcast(ConversationKey.ForChannel(channel));

    /// <summary>
    /// How the next thing the user sends there goes. A channel without an approval sends Direct, whatever the user chose; a message does not
    /// change by itself, so one on Broadcast without an approval is closed (<see cref="BlockOf"/>).
    /// </summary>
    public DeliveryMode SendsAs(ConversationKey conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        return conversation.DirectNode is { } peer ? _delivery.ModeOf(peer) : SendsOnBroadcast(conversation) ? DeliveryMode.Broadcast : DeliveryMode.Direct;
    }

    /// <summary>How far an admin has approved Broadcast there; null on a relay that does not ask, where nothing about approval shows.</summary>
    public ApprovalState? BroadcastApproval(ConversationKey conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        return _mqtt.BroadcastNeedsApproval ? _rule.ApprovalOf(conversation) : null;
    }

    /// <summary>This relay asks for an admin's approval, and this app has no address of Relay Services to ask for one: Broadcast cannot be had from here.</summary>
    public bool CannotAskForBroadcast => _mqtt.BroadcastNeedsApproval && _services is null or { State: ServicesState.NotSetUp };

    /// <summary>Why nothing can be written there right now. A channel always takes something: without an approval it goes Direct.</summary>
    public SendBlock BlockOf(ConversationKey conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (conversation.DirectNode is not { } peer) return SendBlock.None;
        if (_nodes.GetPublicKey(peer) is null) return SendBlock.NoKey;
        if (_delivery.ModeOf(peer) == DeliveryMode.Direct) return SendBlock.None;
        if (!SendsOnBroadcast(conversation)) return SendBlock.NotApproved;
        return HasOurKey(peer) || ChannelsReaching(peer).Any() ? SendBlock.None : SendBlock.DoesNotKnowUs;
    }

    /// <summary>Our channels the node was heard on, the lowest number first.</summary>
    private IEnumerable<MeshChannel> ChannelsHeardOn(uint node)
    {
        var heard = _nodes.GetHeardOn(node);
        return heard.Count == 0 ? [] : _channels.ByNumber.Where(c => heard.Contains(c.Name)).Select(c => ResolveChannel(c.Name));
    }

    /// <summary>Those of them on which we may tell it who we are: the user sends on Broadcast there, approved where that is needed.</summary>
    private IEnumerable<MeshChannel> ChannelsReaching(uint node) => ChannelsHeardOn(node).Where(c => SendsBroadcastOn(c.Name));

    /// <summary>The node can open what we seal for it: it sealed something for us, or our NodeInfo went out on a channel it was heard on.</summary>
    private bool HasOurKey(uint node)
        => _delivery.KnowsUs(node) || (_identity.Current is { } me && ChannelsHeardOn(node).Any(c => AnnouncedOn(c)?.StartsWith(me.UserId + "|", StringComparison.Ordinal) == true));

    /// <summary>
    /// Just before a message to <paramref name="peer"/> goes on the air: a radio cannot open it without our key, so our NodeInfo goes first in
    /// a channel it was heard on, unless it went out in one of them already. The approval of the conversation does not cover that packet,
    /// the channel's does. Throws <see cref="InvalidOperationException"/>, sending nothing, when the message cannot go (<see cref="BlockOf"/>).
    /// </summary>
    private async Task BeforeBroadcastToAsync(uint peer, MeshIdentity me)
    {
        await NamesReadAsync().ConfigureAwait(false);
        if (BlockOf(ConversationKey.ForDirect(peer)) is var block and not SendBlock.None)
            throw new InvalidOperationException(SendBlockText.Of(block, _nodes.DisplayName(peer)));
        if (ChannelsHeardOn(peer).Any(c => AnnouncedOn(c) == NamesOf(me))) return;
        if (ChannelsReaching(peer).FirstOrDefault() is { } channel) await AnnounceNamesOnAsync(channel, me).ConfigureAwait(false);
    }

    // ---- The user's choice ----

    /// <summary>
    /// The user chooses Broadcast. On a relay that asks, an admin is asked first, unless it is approved already or somebody has asked.
    /// <list type="bullet">
    /// <item>A channel keeps the choice at once and sends Direct until it is approved; then it has the number of its approval
    /// (<paramref name="number"/> is what the request carries). On a relay alone it gets <paramref name="number"/> when it has none.</item>
    /// <item>A message goes on Broadcast only once that is approved: until then it stays as it is, and the user chooses again.</item>
    /// </list>
    /// Throws <see cref="InvalidOperationException"/> with a text for the user, changing nothing, when it could not be asked, and before the
    /// first connection: nobody knows yet whether this relay asks, and a choice made on a guess would ask no admin where one is needed.
    /// </summary>
    public async Task ChooseBroadcastAsync(ConversationKey conversation, int? number = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (_mqtt.RelayUnknown) throw new InvalidOperationException(SendBlockText.RelayUnknown);
        if (!_rule.IsApproved(conversation, _mqtt.BroadcastNeedsApproval)) await AskForBroadcastAsync(conversation, number, ct).ConfigureAwait(false);
        if (conversation.DirectNode is { } peer)
        {
            // (an admin's own request is approved at once)
            if (_rule.IsApproved(conversation, _mqtt.BroadcastNeedsApproval)) await _delivery.SetModeAsync(peer, DeliveryMode.Broadcast).ConfigureAwait(false);
            return;
        }
        if (_channels.Find(conversation.Channel) is not { } channel) return;
        if (!_mqtt.BroadcastNeedsApproval && channel.Number is null) await _channels.SetNumberAsync(channel.Name, number, ct).ConfigureAwait(false);
        await _channels.SetModeAsync(channel.Name, DeliveryMode.Broadcast, ct).ConfigureAwait(false);
    }

    /// <summary>The user chooses Direct: at once, and nobody is asked. False for a person never seen on the web app: a radio has no other way than Broadcast.</summary>
    public async Task<bool> ChooseDirectAsync(ConversationKey conversation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (conversation.DirectNode is { } peer) return await _delivery.SetModeAsync(peer, DeliveryMode.Direct).ConfigureAwait(false);
        await _channels.SetModeAsync(conversation.Channel!, DeliveryMode.Direct, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Asks an admin to approve Broadcast there; does nothing while such a request waits. A channel's request carries the number the user
    /// selected. Throws <see cref="InvalidOperationException"/> with a text for the user when it could not be asked.
    /// </summary>
    public async Task AskForBroadcastAsync(ConversationKey conversation, int? number = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (CannotAskForBroadcast || _approvals is null) throw new InvalidOperationException(SendBlockText.CannotAsk);
        if (_rule.ApprovalOf(conversation) == ApprovalState.Pending) return;
        await _approvals.AskAsync(ApprovalKinds.Broadcast, conversation, number, ct).ConfigureAwait(false);
    }

    // ---- A channel's number ----

    /// <summary>Raised when <see cref="SendsAs"/>, <see cref="BroadcastApproval"/> or <see cref="BlockOf"/> may answer otherwise: an approval, a channel or the relay changed.</summary>
    public event Action? OnBroadcastChanged;

    private void OnApprovalsChanged()
    {
        _ = FollowApprovedNumbersAsync();
        AskForWaitingKeys(); // a request to them may have waited for this
        OnBroadcastChanged?.Invoke();
    }

    /// <summary>
    /// Where this relay asks for approvals, a channel's number is what its approval says, the same for every member and whatever other
    /// channel has it here: set once it is approved, gone when the approval is. Left as it is while nobody has said. Never throws.
    /// </summary>
    private async Task FollowApprovedNumbersAsync()
    {
        if (_approvals is null || !_mqtt.BroadcastNeedsApproval) return;
        try
        {
            foreach (var name in _channels.Configs.Select(c => c.Name).ToArray())
            {
                var channel = ConversationKey.ForChannel(name);
                if (_approvals.Get(ApprovalKinds.Broadcast, channel) is var state && state == ApprovalState.Unknown) continue;
                await _channels.SetNumberAsync(name, state == ApprovalState.Approved ? _approvals.NumberOf(channel) : null).ConfigureAwait(false);
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "A channel could not take the number of its approval"); }
    }

    // ---- A refused Broadcast ----

    private void OnOutboundGivenUp(GivenUp given)
    {
        var (kind, id, refusal, unconfirmed) = given;
        switch (kind)
        {
            case OutboundKind.NodeInfo:
                NotAnnounced(id, refusal);
                break;
            case OutboundKind.WebNodeInfo:
                SettleWebAnnounce(id, AnnounceState.Failed);
                break;
            case OutboundKind.Text when refusal != BroadcastRefusal.None:
                GoDirectInstead(id, refusal);
                break;
            case OutboundKind.Position:
                PositionGivenUp(id, refusal);
                break;
            case OutboundKind.Waypoint:
                PinGivenUp(id, refusal, unconfirmed);
                break;
        }
    }

    /// <summary>
    /// Our text or reaction was refused on <c>msh/</c>, so nobody has it: it goes Direct under the same id, in a channel to its members, in a
    /// message only to somebody who was seen on the web app. Else it stays not sent, with the reason. One that the web apps have already
    /// (sent on Broadcast again after a refusal) only gets its reason back. Nothing ever goes the other way by itself.
    /// </summary>
    private void GoDirectInstead(uint id, BroadcastRefusal refusal)
    {
        ChatMessage? held;
        lock (_gate) { held = _pending.TryGetValue(id, out var p) ? _messages.Find(p.Conversation, p.From, id) : null; }
        if (held is null || _identity.Current is not { } me) return;

        if (held.OnWeb) { LeaveOnWeb(held, refusal); return; }
        WebPublish? web = null;
        if (me.NodeNum == held.From && (!held.IsMessage || _delivery.IsSeenOnWeb(held.To)))
        {
            try { web = BuildWebFor(me, held, id); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { _logger.LogDebug(ex, "It cannot go Direct either"); } // the key or the channel is gone
        }
        var now = held with { Mode = web is null ? held.Mode : DeliveryMode.Direct, Refused = refusal };
        lock (_gate) { if (!_messages.Replace(held, now)) return; }
        _archive?.Save(now, true, sealedPacket: web?.Payload);
        if (web is null) return;
        _outbound.EnqueueWeb(web, OutboundKind.WebText); // before it stops counting as failed: it never looks sent meanwhile
        _outbound.ForgetFailed(id);
    }

    /// <summary>The web apps have <paramref name="held"/> from before, and Broadcast did not happen this time either: it says so again, and nothing is sent.</summary>
    private void LeaveOnWeb(ChatMessage held, BroadcastRefusal refusal)
    {
        var now = held with { Mode = DeliveryMode.Direct, Refused = refusal, OnWeb = false };
        lock (_gate)
        {
            if (!_messages.Replace(held, now)) return;
            _unsent.Remove((held.From, held.PacketId));
            _unsentSealed.Remove((held.From, held.PacketId));
            _pending.Remove(held.PacketId);
        }
        _archive?.Save(now, false);
        _outbound.ForgetFailed(held.PacketId);
        OnSendQueueChanged?.Invoke();
    }
}
