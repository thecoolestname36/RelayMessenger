using System.Text;
using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>How far an announce got in one channel.</summary>
public enum AnnounceState { Waiting, Sent, Failed }

/// <summary>
/// "Announce node" in one channel: the way it goes there, and what became of it. <paramref name="Refused"/>: it was meant for Broadcast, which
/// was refused, so it went <see cref="DeliveryMode.Direct"/>.
/// </summary>
public sealed record AnnounceLine(string Channel, DeliveryMode Mode, AnnounceState State = AnnounceState.Waiting, BroadcastRefusal Refused = BroadcastRefusal.None);

// Names and keys (docs/conversation-modes-plan.md §4.7): what others report, ours before the first thing we send on Broadcast in a
// channel, "Announce node", asking somebody unknown who they are, and answering that. Nothing here repeats by itself.
public sealed partial class MessageRouterService
{
    private static readonly TimeSpan ReplyThrottle = TimeSpan.FromMinutes(5);
    private readonly Dictionary<uint, DateTime> _lastReplyTo = new();
    private readonly Dictionary<uint, DateTime> _lastWebReplyTo = new(); // the same for a question on web/ (guarded by _gate)
    /// <summary>At most one NodeInfo reply on the air per this long across all askers (firmware's <c>allocReply</c> refuses within 30 minutes of any NodeInfo). Announces do not count.</summary>
    private static readonly TimeSpan NodeInfoReplyThrottle = TimeSpan.FromMinutes(30);
    /// <summary>A node that lacks our key is sent our NodeInfo at most this often.</summary>
    private static readonly TimeSpan KeyRepairGap = TimeSpan.FromMinutes(1);
    private readonly Dictionary<uint, DateTime> _keyRepairs = new(); // when we last sent a node our NodeInfo for its missing key (guarded by _gate)
    private DateTime? _lastNodeInfoReply;

    /// <summary>
    /// Our NodeInfo to a node whose radio said that it lacks our key, as the radio itself sends its own then: on the channel the answer
    /// came in on, else another one the node was heard on, and only where the user sends on Broadcast (then, else nothing goes). At most
    /// once per <see cref="KeyRepairGap"/> per node. Nothing is sent again: the user taps Resend. The caller has checked that the answer
    /// is live and recent.
    /// </summary>
    private void SendNodeInfoForMissingKey(DecodedMeshPacket decoded, MeshIdentity me)
    {
        var to = decoded.Packet.From;
        var arrival = ArrivalChannel(decoded);
        if (ChannelsReaching(to).OrderByDescending(c => c.Name == arrival).FirstOrDefault() is not { } channel) return;
        var now = Clock();
        lock (_gate)
        {
            if (_keyRepairs.TryGetValue(to, out var last) && now - last < KeyRepairGap) return;
            _keyRepairs[to] = now;
        }
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.NodeInfoData(me), to);
        _outbound.Enqueue(publish, OutboundKind.NodeInfoReply, slot: to); // one per node: a reply to another node never takes its place
    }

    private async Task HandleNodeInfoAsync(DecodedMeshPacket decoded, MeshIdentity? me, bool replayed)
    {
        User user;
        try { user = User.Parser.ParseFrom(decoded.Data!.Payload); }
        catch (InvalidProtocolBufferException) { return; }

        var packet = decoded.Packet;
        _nodes.UpdateUser(UserOf(packet.From, user, PacketTime(decoded)), decoded.RelayTimeUtc, ArrivalChannel(decoded));
        if (_nodes.GetSenderKey(packet.From) is not null) await RetryHeldForKeyAsync(packet.From).ConfigureAwait(false);

        // Never answer a request that is history delivered to us (relay-replay flag): it was answered long ago.
        if (replayed || IsStaleRequest(decoded) || !decoded.Data.WantResponse || me is null || (packet.To != me.NodeNum && packet.To != MeshPacketCodec.BroadcastAddress)) return;
        // As firmware does (broadcast and to-us requests alike): the reply goes to the asker on the channel the request came in on, which
        // is how a radio learns the channel that reaches us. Where the user does not send on Broadcast the app keeps silent on the air.
        if (ArrivalChannel(decoded) is not { } name || !SendsBroadcastOn(name)) return;
        var now = Clock();
        lock (_gate)
        {
            if (_lastReplyTo.TryGetValue(packet.From, out var last) && now - last < ReplyThrottle) return;
            if (_lastNodeInfoReply is { } lastReply && now - lastReply < NodeInfoReplyThrottle) return;
            _lastNodeInfoReply = now;
            _lastReplyTo[packet.From] = now;
        }
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, ResolveChannel(name), MeshPacketCodec.NodeInfoData(me, false, packet.Id), packet.From);
        _outbound.Enqueue(publish, OutboundKind.NodeInfoReply, slot: packet.From);
    }

    private static MeshUser UserOf(uint node, User user, DateTime at)
        => new(node, user.LongName, user.ShortName, user.PublicKey.Length == 32 ? user.PublicKey.ToByteArray() : null, user.HwModel.ToString(), at, user.Role.ToString());

    // ---- Our names, channel by channel ----

    // The names announced on each channel, by channel id: confirmed by the relay (saved), and the latest packet on its way in
    // this page load. Only the latest counts: the queue replaces a waiting one, and an older one already in flight lands
    // before it. A reload loses the queue, so only the confirmed ones count then.
    private Task<Dictionary<string, string>>? _namesRead;
    private readonly Dictionary<string, (uint PacketId, string Names)> _namesSending = new();

    private Task<Dictionary<string, string>> NamesReadAsync()
    {
        lock (_gate) { return _namesRead ??= _identity.GetChannelNamesAsync(); }
    }

    /// <summary>What a NodeInfo of ours tells: a new name or a new key is news in every channel.</summary>
    internal static string NamesOf(MeshIdentity me) => $"{me.UserId}|{me.ShortName}|{me.LongName}";

    /// <summary>What our last NodeInfo told in the channel (<see cref="NamesOf"/>), on its way or confirmed; null when none did, as far as this device knows.</summary>
    private string? AnnouncedOn(MeshChannel channel)
    {
        var id = ChannelId(channel);
        lock (_gate)
        {
            return _namesSending.TryGetValue(id, out var sending) ? sending.Names
                : _namesRead is { IsCompletedSuccessfully: true } read ? read.Result.GetValueOrDefault(id) : null;
        }
    }

    /// <summary>
    /// Just before something of ours goes on the air in a channel: our NodeInfo goes first there, so the others know our name and key. Only
    /// when it has not gone out there yet, or our name or key has changed since; it never repeats by itself. The caller has checked that
    /// the user sends on Broadcast there.
    /// </summary>
    private async Task AnnounceNamesOnAsync(MeshChannel channel, MeshIdentity me)
    {
        await NamesReadAsync().ConfigureAwait(false);
        MeshPublish publish;
        lock (_gate)
        {
            if (AnnouncedOn(channel) == NamesOf(me)) return;
            publish = ClaimNames(channel, me, wantResponse: false);
        }
        _outbound.Enqueue(publish, OutboundKind.NodeInfo, SlotOf(channel));
    }

    /// <summary>Our NodeInfo for everybody on the channel, noted as on its way.</summary>
    private MeshPublish ClaimNames(MeshChannel channel, MeshIdentity me, bool wantResponse)
    {
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.NodeInfoData(me, wantResponse));
        lock (_gate) { _namesSending[ChannelId(channel)] = (publish.Packet.Id, NamesOf(me)); }
        return publish;
    }

    private void ConfirmNames(uint packetId)
    {
        Dictionary<string, string> save;
        string channel;
        (uint PacketId, string Names) sent;
        var current = _channels.Channels.Select(ChannelId).ToHashSet();
        lock (_gate)
        {
            // An older packet of the channel (already in flight when a newer one was claimed) changes nothing: the newer one lands after it.
            channel = _namesSending.FirstOrDefault(e => e.Value.PacketId == packetId).Key;
            if (channel is null || _namesRead is not { IsCompletedSuccessfully: true } read) return;
            _namesSending.Remove(channel, out sent);
            read.Result[channel] = sent.Names;
            foreach (var gone in read.Result.Keys.Where(k => !current.Contains(k)).ToList()) read.Result.Remove(gone);
            save = new(read.Result);
        }
        _ = _identity.SetChannelNamesAsync(save); // never throws
        // The mesh knows us now; not when the key changed while the packet was on its way.
        if (_identity.Current is { } me && sent.Names.StartsWith(me.UserId + "|", StringComparison.Ordinal)) _ = _identity.MarkParticipatingAsync();
        SettleAnnounce(channel, l => l.Mode == DeliveryMode.Broadcast ? l with { State = AnnounceState.Sent } : l);
    }

    /// <summary>
    /// Our NodeInfo did not go out: the next thing we send there takes it along again. One the app sent by itself says nothing; "Announce
    /// node" goes Direct where Broadcast was refused, and its line says why.
    /// </summary>
    private void NotAnnounced(uint packetId, BroadcastRefusal refusal)
    {
        string? id;
        lock (_gate)
        {
            id = _namesSending.FirstOrDefault(e => e.Value.PacketId == packetId).Key;
            if (id is null) return;
            _namesSending.Remove(id);
            if (_announced.FirstOrDefault(l => l.Id == id).Line is not { State: AnnounceState.Waiting }) return;
        }
        if (refusal != BroadcastRefusal.None && _identity.Current is { } me && _channels.Channels.FirstOrDefault(c => ChannelId(c) == id) is { } channel)
        {
            SettleAnnounce(id, l => l with { Mode = DeliveryMode.Direct, Refused = refusal });
            AnnounceOnWeb(me, channel);
        }
        else SettleAnnounce(id, l => l with { State = AnnounceState.Failed });
    }

    /// <summary>A channel as others see it, name and key, without storing the key a second time.</summary>
    internal static string ChannelId(MeshChannel c)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([.. Encoding.UTF8.GetBytes(c.Name), 0, .. c.Key]).AsSpan(0, 8));

    private static uint SlotOf(MeshChannel channel) => unchecked((uint)ChannelId(channel).GetHashCode());

    // ---- "Announce node" ----

    private List<(string Id, AnnounceLine Line)> _announced = [];           // the last announce, one line for each channel (guarded by _gate)
    private readonly Dictionary<uint, string> _announcingOnWeb = new();     // its messages on web/ that are on their way: the channel's id (guarded by _gate)

    /// <summary>Where the last "Announce node" went, channel by channel, and what became of it.</summary>
    public IReadOnlyList<AnnounceLine> LastAnnounce
    {
        get { lock (_gate) { return _announced.ConvertAll(l => l.Line); } }
    }

    public event Action? OnAnnounceChanged;

    /// <summary>
    /// The user announces their node: in every channel they can send in, the way they send there. On Broadcast it is a NodeInfo on
    /// <c>msh/</c>, Direct a <c>nodeinfo</c> to the channel's web apps. <see cref="LastAnnounce"/> tells where it went and follows it.
    /// Does nothing while the one before is still on its way.
    /// </summary>
    public async Task AnnounceNodeAsync(CancellationToken ct = default)
    {
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        await _channels.EnsureLoadedAsync().ConfigureAwait(false);
        await NamesReadAsync().ConfigureAwait(false);
        var to = _channels.ByNumber.Select(c => ResolveChannel(c.Name)).Select(c => (Channel: c, OnAir: SendsBroadcastOn(c.Name)))
            // Where nothing Direct can go on this connection there is nothing to announce.
            .Where(c => c.OnAir || _mqtt.ChannelStatus(DirectKeyOf(c.Channel).ChannelId) is not (WebChannelStatus.OverLimit or WebChannelStatus.Unproven)).ToList();
        lock (_gate)
        {
            if (_announced.Exists(l => l.Line.State == AnnounceState.Waiting)) return;
            _announced = to.ConvertAll(c => (ChannelId(c.Channel), new AnnounceLine(c.Channel.Name, c.OnAir ? DeliveryMode.Broadcast : DeliveryMode.Direct)));
        }
        OnAnnounceChanged?.Invoke();
        foreach (var (channel, onAir) in to)
        {
            if (onAir) _outbound.Enqueue(ClaimNames(channel, me, wantResponse: true), OutboundKind.NodeInfo, SlotOf(channel));
            else AnnounceOnWeb(me, channel);
        }
    }

    /// <summary>Our NodeInfo, Meshtastic's own, sealed for the web apps of the channel's members.</summary>
    private void AnnounceOnWeb(MeshIdentity me, MeshChannel channel)
    {
        var web = SealFor(me, channel, WebTopic.NodeInfo, MeshCrypto.NewPacketId(), WhoWeAre(me));
        lock (_gate) { _announcingOnWeb[web.Id] = ChannelId(channel); }
        _outbound.EnqueueWeb(web, OutboundKind.WebNodeInfo);
    }

    private static byte[] WhoWeAre(MeshIdentity me) => MeshPacketCodec.NodeInfoData(me).Payload.ToByteArray();

    private void SettleWebAnnounce(uint id, AnnounceState state)
    {
        string? channel;
        lock (_gate) { if (!_announcingOnWeb.Remove(id, out channel)) return; }
        SettleAnnounce(channel, l => l with { State = state });
    }

    private void SettleAnnounce(string channelId, Func<AnnounceLine, AnnounceLine> change)
    {
        lock (_gate)
        {
            var i = _announced.FindIndex(l => l.Id == channelId && l.Line.State == AnnounceState.Waiting);
            if (i < 0) return;
            _announced[i] = (channelId, change(_announced[i].Line));
        }
        OnAnnounceChanged?.Invoke();
    }

    // ---- Who somebody is ----

    /// <summary>How long the app waits before it asks a radio by itself: a few random seconds, so not every app on a channel asks at once and one answer serves all.</summary>
    internal Func<TimeSpan> AskRadioDelay { get; set; } = () => TimeSpan.FromSeconds(2 + 6 * Random.Shared.NextDouble());

    /// <summary>Somebody is asked by the app itself again only after this long.</summary>
    private static readonly TimeSpan AskNodeInfoGap = TimeSpan.FromHours(24);

    // When each sender was last asked who they are (guarded by _gate). Saved with the held messages, so a page load does not ask again.
    private readonly Dictionary<uint, DateTime> _askedNodeInfo = new();

    // The key each person was asked under on web/ (guarded by _gate): an answer from somebody unknown is taken from that key alone.
    private readonly Dictionary<uint, byte[]> _askedOnWeb = new();

    /// <summary>No name is known for the node, or a message of theirs waits for their key.</summary>
    private bool IsUnknown(uint node) => _nodes.GetUser(node) is not { LongName.Length: > 0 } || IsWaitingForNodeInfo(node);

    /// <summary>
    /// Asks an unknown sender who they are, the way that reaches them, at most once per <see cref="AskNodeInfoGap"/>. A web user
    /// (<paramref name="webKey"/>, the key the relay proved for them): them alone, sealed, on <c>web/</c>, which is no broadcast. A radio:
    /// with a NodeInfo that asks for one, after a few seconds (<see cref="AskRadioDelay"/>) and only when it is still unknown then, on a
    /// channel it was heard on where the user sends on Broadcast, <paramref name="arrival"/> first. Where that is not so, a radio is not
    /// asked, and may be later. Never throws.
    /// </summary>
    private async Task AskNodeInfoAsync(uint from, byte[]? webKey, string? arrival = null)
    {
        DateTime? before;
        lock (_gate)
        {
            before = _askedNodeInfo.TryGetValue(from, out var last) ? last : null;
            if (before is { } b && Clock() - b < AskNodeInfoGap) return;
            _askedNodeInfo[from] = Clock();
            _heldDirty = true;
        }
        var asked = false;
        try
        {
            var me = await _identity.GetAsync().ConfigureAwait(false);
            if (webKey is not null)
            {
                AskOnWeb(me, webKey);
                asked = true;
                return;
            }
            if (!ChannelsReaching(from).Any()) return;
            if (AskRadioDelay() is var wait && wait > TimeSpan.Zero) await Task.Delay(wait).ConfigureAwait(false);
            asked = !IsUnknown(from); // their NodeInfo has come meanwhile
            if (asked || !_mqtt.IsConnected || ChannelsReaching(from).OrderByDescending(c => c.Name == arrival).FirstOrDefault() is not { } channel) return;
            AskOnMesh(me, from, channel);
            asked = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Could not ask {Node} for its node info yet", from); }
        finally
        {
            if (!asked) lock (_gate) { if (before is { } b) _askedNodeInfo[from] = b; else _askedNodeInfo.Remove(from); }
        }
    }

    /// <summary>The question on <c>web/</c>: a <c>nodeinfo</c> with nothing in it.</summary>
    private void AskOnWeb(MeshIdentity me, byte[] key)
    {
        lock (_gate) _askedOnWeb[MeshNodeNumber.FromPublicKey(key)] = key;
        _outbound.EnqueueWeb(SealFor(me, key, WebTopic.NodeInfo, MeshCrypto.NewPacketId(), []), OutboundKind.WebNodeInfo);
    }

    private void AskOnMesh(MeshIdentity me, uint to, MeshChannel channel)
        => _outbound.Enqueue(MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.NodeInfoData(me, wantResponse: true), to), OutboundKind.NodeInfoRequest, to);

    /// <summary>
    /// Android's "Request user info". A person seen on the web app is asked there, sealed, which is no broadcast. Anybody else gets our
    /// NodeInfo, asking for theirs (<c>want_response</c>), so a removed node's current key arrives live at once. It goes on the node's
    /// recorded channel (see <see cref="NodeService.GetRecordedChannel"/>), with no fallback to another one: when there is none, it was
    /// removed, the user does not send on Broadcast there, or the relay is not connected, nothing is sent and this throws <see cref="InvalidOperationException"/> with
    /// the same words as a position request (<see cref="PositionRequestText"/>).
    /// Queued like any publish (paced). It is a separate kind from our NodeInfo to everybody, so neither replaces the other.
    /// </summary>
    public async Task RequestUserInfoAsync(uint to, CancellationToken ct = default)
    {
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        if (to == me.NodeNum || to == MeshPacketCodec.BroadcastAddress || to < 4)
            throw new ArgumentException("Pick another node.", nameof(to));
        if (_delivery.IsSeenOnWeb(to) && _nodes.GetPublicKey(to) is { } key && _mqtt.WebDm == WebDmStatus.Ready) { AskOnWeb(me, key); return; }
        if (RequestChannel(to, out var channel) is { } failure) throw new InvalidOperationException(PositionRequestText.Message(failure));
        AskOnMesh(me, to, channel!);
    }

    /// <summary>
    /// A <c>nodeinfo</c> from <paramref name="t"/>'s sender: Meshtastic's own <c>User</c> message. Dropped: one whose key is not the
    /// topic's <c>from</c>, and, in a message, one from somebody unknown whose key was not asked: a radio asked over the air answers there, and
    /// who sends here under its number has only made a key for it. An empty one asks who we are.
    /// </summary>
    private async Task HandleWebNodeInfoAsync(MeshIdentity me, WebTopic t, uint id, byte[] content, DateTime? relayTimeUtc, bool replayed)
    {
        var (from, key) = (t.FromNode, t.FromKey);
        if (key.AsSpan().SequenceEqual(me.PublicKey)) return; // our own, from another device
        if (content.Length == 0)
        {
            if (t.IsMessage && !replayed && MarkSeen(from, id)) await TellWhoWeAreAsync(me, from, key).ConfigureAwait(false);
            return;
        }
        User user;
        try { user = User.Parser.ParseFrom(content); }
        catch (InvalidProtocolBufferException) { return; }
        if (!user.PublicKey.Span.SequenceEqual(key)) return;
        if (t.IsMessage)
        {
            bool asked;
            lock (_gate) { asked = _askedOnWeb.TryGetValue(from, out var under) && key.AsSpan().SequenceEqual(under); }
            if (!asked && _nodes.GetPublicKey(from) is null) return;
        }
        if (!await TakesFromMemberAsync(me, t, id, user.LongName, user.ShortName, relayTimeUtc).ConfigureAwait(false)) return;
        _nodes.UpdateUser(UserOf(from, user, NotLaterThanNow(relayTimeUtc)), relayTimeUtc);
    }

    /// <summary>
    /// Answers a question on <c>web/</c>, to the asker alone: only when our NodeInfo has gone out on the mesh before, so it tells nobody more
    /// than the mesh knows already, and at most once per <see cref="ReplyThrottle"/> for one asker.
    /// </summary>
    private async Task TellWhoWeAreAsync(MeshIdentity me, uint to, byte[] key)
    {
        if (to == me.NodeNum || (_nodes.GetPublicKey(to) is { } recorded && !recorded.AsSpan().SequenceEqual(key))) return;
        if (!await _identity.IsParticipatingAsync().ConfigureAwait(false)) return;
        var now = Clock();
        lock (_gate)
        {
            if (_lastWebReplyTo.TryGetValue(to, out var last) && now - last < ReplyThrottle) return;
            if (_lastWebReplyTo.Count >= 100) foreach (var old in _lastWebReplyTo.Where(r => now - r.Value >= ReplyThrottle).Select(r => r.Key).ToList()) _lastWebReplyTo.Remove(old);
            _lastWebReplyTo[to] = now;
        }
        _outbound.EnqueueWeb(SealFor(me, key, WebTopic.NodeInfo, MeshCrypto.NewPacketId(), WhoWeAre(me)), OutboundKind.WebNodeInfo);
    }
}
