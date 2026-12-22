using System.Text;
using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Services.Mesh;

namespace RelayMessenger.Client.Services;

// Names and keys (NodeInfo): what the mesh reports, our own announcements (only once we take part) and the answers to requests.
public sealed partial class MessageRouterService
{
    private static readonly TimeSpan ReplyThrottle = TimeSpan.FromMinutes(5);
    private readonly Dictionary<uint, DateTime> _lastReplyTo = new();
    /// <summary>At most one NodeInfo reply per this long across all askers (firmware's <c>allocReply</c> refuses within 30 minutes of any NodeInfo). Announces do not count.</summary>
    private static readonly TimeSpan NodeInfoReplyThrottle = TimeSpan.FromMinutes(30);
    /// <summary>A node that lacks our key is sent our NodeInfo at most this often.</summary>
    private static readonly TimeSpan KeyRepairGap = TimeSpan.FromMinutes(1);
    private readonly Dictionary<uint, DateTime> _keyRepairs = new(); // when we last sent a node our NodeInfo for its missing key (guarded by _gate)
    private DateTime? _lastNodeInfoReply;
    private DateTime _lastNodeInfoUtc = DateTime.MinValue;

    /// <summary>While we take part and are connected, our NodeInfo is announced again after this long without one (firmware: every 3 hours).</summary>
    internal TimeSpan NodeInfoBroadcastInterval { get; set; } = TimeSpan.FromHours(3);

    /// <summary>A page load announces only when the last announce (saved across loads) is at least this old.</summary>
    internal TimeSpan StartAnnounceGap { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How often the periodic announce checks whether it is due (tests shorten it).</summary>
    internal TimeSpan NodeInfoCheckInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Announces our NodeInfo whenever <see cref="NodeInfoBroadcastInterval"/> has passed since the last one (any announce resets the wait). Never throws.</summary>
    private async Task PeriodicAnnounceLoopAsync()
    {
        while (true)
        {
            try
            {
                var tick = NodeInfoCheckInterval < NodeInfoBroadcastInterval ? NodeInfoCheckInterval : NodeInfoBroadcastInterval;
                await Task.Delay(tick).ConfigureAwait(false);
                if (_mqtt.IsConnected && Clock() - _lastNodeInfoUtc >= NodeInfoBroadcastInterval)
                    await AnnounceIfParticipatingAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Periodic NODEINFO announce failed");
                try { await Task.Delay(NodeInfoCheckInterval).ConfigureAwait(false); } catch { }
            }
        }
    }

    /// <summary>
    /// Our NodeInfo to a node whose radio said that it lacks our key, as the radio itself sends its own then, on the channel the
    /// answer came in on (none for a sealed answer: then nothing goes), at most once per <see cref="KeyRepairGap"/> per node.
    /// Nothing is sent again: the user taps Resend. The caller has checked that the answer is live and recent.
    /// </summary>
    private async Task SendNodeInfoForMissingKeyAsync(DecodedMeshPacket decoded, MeshIdentity me)
    {
        if (ArrivalChannel(decoded) is not { } name) return;
        var to = decoded.Packet.From;
        if (!await _identity.IsParticipatingAsync().ConfigureAwait(false)) return;
        var now = Clock();
        lock (_gate)
        {
            if (_keyRepairs.TryGetValue(to, out var last) && now - last < KeyRepairGap) return;
            _keyRepairs[to] = now;
        }
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, ResolveChannel(name), MeshPacketCodec.NodeInfoData(me), to);
        _outbound.Enqueue(publish, OutboundKind.NodeInfoReply, slot: to); // one per node: a reply to another node never takes its place
    }

    private async Task HandleNodeInfoAsync(DecodedMeshPacket decoded, MeshIdentity? me, bool replayed)
    {
        User user;
        try { user = User.Parser.ParseFrom(decoded.Data!.Payload); }
        catch (InvalidProtocolBufferException) { return; }

        var packet = decoded.Packet;
        _nodes.UpdateUser(new MeshUser(
            packet.From,
            user.LongName,
            user.ShortName,
            user.PublicKey.Length == 32 ? user.PublicKey.ToByteArray() : null,
            user.HwModel.ToString(),
            PacketTime(decoded),
            user.Role.ToString()), decoded.RelayTimeUtc, ArrivalChannel(decoded));
        if (_nodes.GetSenderKey(packet.From) is not null) await RetryHeldForKeyAsync(packet.From).ConfigureAwait(false);

        // Never answer a request that is history delivered to us (relay-replay flag): it was answered long ago.
        var stale = replayed || IsStaleRequest(decoded);
        if (!stale && decoded.Data.WantResponse && me is not null &&
            (packet.To == me.NodeNum || packet.To == MeshPacketCodec.BroadcastAddress))
        {
            // Nothing is consumed before we take part: a request that met silence may be asked again.
            if (!await _identity.IsParticipatingAsync().ConfigureAwait(false)) return;
            // As firmware does (broadcast and to-us requests alike): the reply goes to the asker on the channel the request
            // came in on, which is how a radio learns the channel that reaches us. A request with no channel (a direct
            // message) is answered with our usual broadcast announce on the primary channel.
            var channel = ArrivalChannel(decoded) is { } name ? _channels.Channels.FirstOrDefault(c => c.Name == name) : null;
            var now = Clock();
            lock (_gate)
            {
                if (_lastReplyTo.TryGetValue(packet.From, out var last) && now - last < ReplyThrottle) return;
                if (_lastNodeInfoReply is { } lastReply && now - lastReply < NodeInfoReplyThrottle) return;
                _lastNodeInfoReply = now;
                _lastReplyTo[packet.From] = now;
            }
            if (channel is not null)
                await ReplyNodeInfoAsync(packet.From, channel, packet.Id).ConfigureAwait(false);
            else
                await AnnounceIfParticipatingAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Our NodeInfo to one node, on <paramref name="channel"/>, answering its request (<paramref name="requestId"/>); the caller has checked that we take part.</summary>
    private async Task ReplyNodeInfoAsync(uint to, MeshChannel channel, uint requestId)
    {
        var me = await _identity.GetAsync().ConfigureAwait(false);
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.NodeInfoData(me, false, requestId), to);
        _outbound.Enqueue(publish, OutboundKind.NodeInfoReply, slot: to);
    }

    /// <summary>
    /// Announces our NodeInfo only once this browser takes part in the mesh (see <see cref="MeshIdentityService.IsParticipatingAsync"/>):
    /// a browser that has not sent anything yet stays silent, also towards other nodes asking for it.
    /// </summary>
    public async Task AnnounceIfParticipatingAsync(CancellationToken ct = default)
    {
        if (!await _identity.IsParticipatingAsync().ConfigureAwait(false)) return;
        await SendNodeInfoAsync(false, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Called by every send the user makes (text, DM, position, waypoint): the first one announces our NodeInfo, queued
    /// ahead of it, so the others learn our name and key (needed for DMs) as we start to take part.
    /// </summary>
    private async Task EnsureParticipatingAsync(CancellationToken ct)
    {
        if (!await _identity.MarkParticipatingAsync().ConfigureAwait(false)) return;
        await SendNodeInfoAsync(false, ct).ConfigureAwait(false);
        AskForWaitingKeys(); // a request to them waited for this
    }

    public async Task SendNodeInfoAsync(bool wantResponse = false, CancellationToken ct = default)
    {
        await _identity.MarkParticipatingAsync().ConfigureAwait(false);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var channel = ResolveChannel(null);

        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.NodeInfoData(me, wantResponse));
        await ClaimNamesAsync(channel, me, publish.Packet.Id, always: true).ConfigureAwait(false);
        _outbound.Enqueue(publish, OutboundKind.NodeInfo);
        _lastNodeInfoUtc = Clock(); // saved only once the relay has it (OnOutboundSent): a reload before that announces again
    }

    // The names announced on each channel, by channel id: confirmed by the relay (saved), and the latest packet on its way in
    // this page load. Only the latest counts: the queue replaces a waiting one, and an older one already in flight lands
    // before it. A reload loses the queue, so only the confirmed ones count then.
    private Task<Dictionary<string, ChannelNames>>? _namesRead;
    private readonly Dictionary<string, (uint PacketId, string Names)> _namesSending = new();

    /// <summary>
    /// Our announce goes out on the primary channel only (as a radio's), so whoever talks with us on another one, or was away and
    /// reads it from stored history, would keep our old names. So the first text, position or waypoint on a channel since they
    /// changed, or since the relay restarted (its history is in memory only), is preceded by a NodeInfo there. A channel we only
    /// read never gets one.
    /// </summary>
    private async Task AnnounceNamesOnAsync(MeshChannel channel, MeshIdentity me)
    {
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.NodeInfoData(me));
        if (await ClaimNamesAsync(channel, me, publish.Packet.Id).ConfigureAwait(false))
            _outbound.Enqueue(publish, OutboundKind.ChannelNodeInfo, unchecked((uint)ChannelId(channel).GetHashCode()));
    }

    /// <summary>Notes that <paramref name="packetId"/> carries our names to a channel. False (nothing noted, unless <paramref name="always"/>) when this relay already has them there, or they are on their way.</summary>
    private async Task<bool> ClaimNamesAsync(MeshChannel channel, MeshIdentity me, uint packetId, bool always = false)
    {
        Task<Dictionary<string, ChannelNames>> read;
        lock (_gate) { read = _namesRead ??= _identity.GetChannelNamesAsync(); }
        var confirmed = await read.ConfigureAwait(false);
        var id = ChannelId(channel);
        var names = $"{MeshPacketCodec.FormatNodeId(me.NodeNum)}|{me.ShortName}|{me.LongName}";
        var epoch = _services?.EpochMs; // History's start from Relay Services; null (Services off or unreachable): only the names count
        lock (_gate)
        {
            if (!always)
            {
                if (_namesSending.TryGetValue(id, out var latest)) { if (latest.Names == names) return false; }
                else if (confirmed.TryGetValue(id, out var known) && known?.Names == names && (epoch is null || known.Epoch == epoch)) return false;
            }
            _namesSending[id] = (packetId, names);
            return true;
        }
    }

    private void ConfirmNames(uint packetId)
    {
        Dictionary<string, ChannelNames> save;
        var current = _channels.Channels.Select(ChannelId).ToHashSet();
        lock (_gate)
        {
            // An older packet of the channel (already in flight when a newer one was claimed) changes nothing: the newer one lands after it.
            var channel = _namesSending.FirstOrDefault(e => e.Value.PacketId == packetId).Key;
            if (channel is null || _namesRead is not { IsCompletedSuccessfully: true } read) return;
            _namesSending.Remove(channel, out var sent);
            // The relay that just acknowledged the packet is the one that holds it.
            read.Result[channel] = new ChannelNames(sent.Names, _services?.EpochMs);
            foreach (var gone in read.Result.Keys.Where(k => !current.Contains(k)).ToList()) read.Result.Remove(gone);
            save = new(read.Result);
        }
        _ = _identity.SetChannelNamesAsync(save); // never throws
    }

    /// <summary>A channel as others see it, name and key, without storing the key a second time.</summary>
    private static string ChannelId(MeshChannel c)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([.. Encoding.UTF8.GetBytes(c.Name), 0, .. c.Key]).AsSpan(0, 8));

    /// <summary>
    /// Android's "Request user info": sends our NodeInfo straight to <paramref name="to"/>, asking it to answer with its own
    /// (<c>want_response</c>), so a removed node's current key arrives live at once. It goes on the node's recorded channel
    /// (see <see cref="NodeService.GetRecordedChannel"/>), with no fallback to another one: when there is none, it was
    /// removed, or the relay is not connected, nothing is sent and this throws <see cref="InvalidOperationException"/> with
    /// the same words as a position request (<see cref="PositionRequestText"/>).
    /// Queued like any publish (paced). It is a separate kind from our broadcast announce, so neither replaces the other.
    /// </summary>
    public async Task RequestUserInfoAsync(uint to, CancellationToken ct = default)
    {
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        if (to == me.NodeNum || to == MeshPacketCodec.BroadcastAddress || to < 4)
            throw new ArgumentException("Pick another node.", nameof(to));
        if (RequestChannel(to, out var channel) is { } failure) throw new InvalidOperationException(PositionRequestText.Message(failure));
        await _identity.MarkParticipatingAsync().ConfigureAwait(false);
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel!, MeshPacketCodec.NodeInfoData(me, wantResponse: true), to);
        _outbound.Enqueue(publish, OutboundKind.NodeInfoRequest, to);
    }
}
