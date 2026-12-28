using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

// "Brad shared a link": the line in a channel's thread that stands where the history of a link begins (docs/history-link-plan.md).
// RADIO SAFETY: it goes on web/ only, whichever way the member sends in the channel.
public sealed partial class MessageRouterService
{
    /// <summary>
    /// Tells the channel that we made a link to it, and returns when. The message has the id <paramref name="id"/>, by which the server knows which
    /// word of ours it signs for. Sent at once and not queued: a link is no good before the relay has it. Throws what
    /// <see cref="IMqttService.PublishWebAsync(string, byte[], CancellationToken)"/> throws when it did not go out.
    /// </summary>
    public async Task<DateTime> TellOfLinkAsync(string channelName, uint id, CancellationToken ct = default)
    {
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var channel = ResolveChannel(channelName);
        var share = SealFor(me, channel, WebTopic.Share, id, ServicesJson.Serialize(new WebShare(RelayNowMs, me.LongName, me.ShortName)));
        await _mqtt.PublishWebAsync(share.Topic, share.Payload, ct).ConfigureAwait(false);
        var at = RelayNowUtc;
        AddMessage(LinkNote(share.Id, me.NodeNum, me.LongName, channel.Name, ours: true, at, RelayMsOf(at)));
        return at;
    }

    /// <summary>The line in the thread. It has no words of its own: whoever shows it knows them (<see cref="ThreadText.LinkShared"/>).</summary>
    private static ChatMessage LinkNote(uint id, uint from, string name, string channel, bool ours, DateTime at, long? relayMs)
        => new(id, from, MeshPacketCodec.BroadcastAddress, name, string.Empty, channel, IsMessage: false, ours, at, relayMs, DeliveryMode.Direct, IsLinkNote: true);
}
