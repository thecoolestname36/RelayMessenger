using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>
/// RADIO SAFETY: the one gate in front of <c>msh/</c>, where radios transmit what is published (docs/conversation-modes-plan.md §5.6).
/// Everything the app publishes there goes through <see cref="IMqttService.PublishAsync"/>, which asks this as the last thing before the
/// packet leaves, so no caller can go around it, and what waited in the queue is judged by how things stand when its turn comes.
/// <list type="bullet">
/// <item>Only a packet from our own node passes: nothing the app received from somebody else, live or from history, can go out again.</item>
/// <item>A packet on a channel passes only while the user sends on Broadcast there, the channel has a number and, on a relay that asks
/// for it, an admin has approved the channel (<see cref="BroadcastRule"/>). There is no exception for a packet to one node.</item>
/// <item>A message sealed for one person (<c>PKI</c>), an acknowledgment too, passes only while the conversation with that person is on
/// Broadcast on this device and, on such a relay, approved.</item>
/// <item>Anything else never passes: a channel we do not have (any more), an open (<c>decoded</c>) packet, an envelope that names
/// another channel than its topic. A radio looks at the envelope alone, so the two have to agree.</item>
/// </list>
/// </summary>
public sealed class MeshGate(MeshIdentityService identity, ChannelService channels, BroadcastRule rule)
{
    /// <param name="needsApproval">This relay asks for an admin's approval (<see cref="IMqttService.BroadcastNeedsApproval"/>).</param>
    public MeshPass Check(string topic, byte[] payload, bool needsApproval)
    {
        if (!MeshTopic.TryParse(topic, out var named)) return MeshPass.Refused;
        ServiceEnvelope envelope;
        try { envelope = ServiceEnvelope.Parser.ParseFrom(payload); }
        catch (InvalidProtocolBufferException) { return MeshPass.Refused; }

        if (envelope.Packet is not { PayloadVariantCase: MeshPacket.PayloadVariantOneofCase.Encrypted } packet) return MeshPass.Refused;
        if (identity.Current is not { } me || packet.From != me.NodeNum) return MeshPass.Refused;
        if (!named.SequenceEqual(envelope.ChannelId)) return MeshPass.Refused;

        ConversationKey conversation;
        if (packet.PkiEncrypted)
        {
            if (envelope.ChannelId != MeshTopic.PkiChannel || packet.To == MeshPacketCodec.BroadcastAddress) return MeshPass.Refused;
            conversation = ConversationKey.ForDirect(packet.To);
        }
        else
        {
            // The hash tells a channel from one of the same name with another key, which it may have been when the packet was made.
            if (channels.Find(envelope.ChannelId) is not { } channel || MeshChannel.FromBase64(channel.Name, channel.Psk).Hash != packet.Channel) return MeshPass.Refused;
            conversation = ConversationKey.ForChannel(channel.Name);
        }
        return rule.Judge(conversation, needsApproval);
    }
}
