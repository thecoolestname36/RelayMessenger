using RelayMessenger.Server.RelayBroker.Broker;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.RelayBroker.UnitTests;

/// <summary>Step 2b of the relay's check (docs/approvals-contract.md §2.2): the envelope says what its topic says, and says it one way only.</summary>
public class BroadcastEnvelopeTests
{
    private const uint Node = 0x00002601;

    private static bool Reads(byte[] envelope, string channel = "Hikers") => BroadcastEnvelope.TryRead(TestRelay.TopicOf(channel), envelope, out _);

    [Fact]
    public void AnEnvelopeOfItsTopicsChannel_IsRead()
    {
        Assert.True(BroadcastEnvelope.TryRead(TestRelay.TopicOf("Hikers"), Proto.Envelope(Proto.Packet(to: Node)), out var header));
        Assert.Equal((ConversationId.Channel("Hikers", 113), 7u, Node), (header.Conversation, header.From, header.To));
        Assert.True(Reads(Proto.Envelope(Proto.Packet(), "Café"), "Café"));
        Assert.True(Reads(Proto.Envelope(Proto.Packet(channel: 255))));
    }

    [Fact]
    public void ASealedMessage_IsRead()
    {
        Assert.True(BroadcastEnvelope.TryRead(TestRelay.TopicOf("PKI"), Proto.Envelope(Proto.Packet(to: Node, channel: 0), "PKI"), out var header));
        Assert.True(header.Conversation.IsMessage);
        Assert.Equal((7u, Node), (header.From, header.To));
    }

    [Fact]
    public void OtherFieldsOfAPacket_AreNoneOfItsBusiness()
    {
        // rx_time, rx_snr, hop_limit, want_ack, and one no version of Meshtastic has.
        byte[] packet = [.. Proto.Packet(), .. Proto.Fixed32(7, 1), .. Proto.Fixed32(8, 1), .. Proto.Varint(9, 3), .. Proto.Varint(10, 1), .. Proto.Bytes(99, 1), .. Proto.Bytes(99, 1)];
        Assert.True(Reads([.. Proto.Envelope(packet), .. Proto.Bytes(99, 1)]));
    }

    public static TheoryData<string, string, byte[]> Refused()
    {
        var packet = Proto.Packet();
        var sealedPacket = Proto.Packet(to: Node, channel: 0);
        return new()
        {
            { "another channel", "Hikers", Proto.Envelope(packet, "Ridge") },
            { "the same name in another case", "Hikers", Proto.Envelope(packet, "hikers") },
            { "a person in the topic, a channel in the envelope", "PKI", Proto.Envelope(sealedPacket, "Hikers") },
            { "a channel in the topic, a person in the envelope", "Hikers", Proto.Envelope(sealedPacket, "PKI") },
            { "no channel", "Hikers", Proto.Bytes(1, packet) },
            { "no channel, sealed", "PKI", Proto.Bytes(1, sealedPacket) },
            { "two channels, the topic's last", "Hikers", [.. Proto.Text(2, "Ridge"), .. Proto.Envelope(packet)] },
            { "two channels, the topic's first", "Hikers", [.. Proto.Envelope(packet), .. Proto.Text(2, "Ridge")] },
            { "a channel in another form", "Hikers", [.. Proto.Envelope(packet), .. Proto.Varint(2, 1)] },
            { "two packets", "Hikers", [.. Proto.Bytes(1, Proto.Packet(channel: 8)), .. Proto.Envelope(packet)] },
            { "open", "Hikers", Proto.Envelope(Proto.Packet(payload: Proto.Open)) },
            { "open, sealed topic", "PKI", Proto.Envelope(Proto.Packet(to: Node, channel: 0, payload: Proto.Open), "PKI") },
            { "encrypted, then open: a radio takes the last", "Hikers", Proto.Envelope([.. packet, .. Proto.Open]) },
            { "open, then encrypted", "Hikers", Proto.Envelope([.. Proto.Open, .. packet]) },
            { "neither open nor encrypted", "Hikers", Proto.Envelope(Proto.Packet(payload: [])) },
            { "two channel hashes", "Hikers", Proto.Envelope([.. Proto.Varint(3, 8), .. packet]) },
            { "a channel hash of more than a byte", "Hikers", Proto.Envelope(Proto.Packet(channel: 256 + 113)) },
            { "a channel hash in another form", "Hikers", Proto.Envelope([.. packet, .. Proto.Fixed32(3, 8)]) },
            { "two recipients", "PKI", Proto.Envelope([.. Proto.Fixed32(2, 0x99), .. sealedPacket], "PKI") },
            { "two senders", "PKI", Proto.Envelope([.. Proto.Fixed32(1, 0x99), .. sealedPacket], "PKI") },
            { "a sealed message to everyone", "PKI", Proto.Envelope(Proto.Packet(channel: 0), "PKI") },
            // A radio tries it on its channels: the approval of a conversation would open a channel nobody approved.
            { "a sealed message with a channel's hash", "PKI", Proto.Envelope(Proto.Packet(to: Node), "PKI") },
            { "a sealed message to nobody", "PKI", Proto.Envelope(Proto.Packet(to: 0, channel: 0), "PKI") },
            { "no sender", "Hikers", Proto.Envelope(Proto.Packet(from: 0)) },
            // Some readers cut a tag off at 32 bits, and see an open payload here.
            { "a tag of more than 32 bits", "Hikers", Proto.Envelope([.. packet, .. Proto.Number((1UL << 32) | (4 << 3) | 2), 0]) },
            { "cut off", "Hikers", Proto.Envelope(packet)[..^3] },
            { "a packet that is cut off", "Hikers", Proto.Envelope(packet[..^2]) },
            { "nothing", "Hikers", [] },
            { "no envelope", "Hikers", "hello"u8.ToArray() },
        };
    }

    [Theory, MemberData(nameof(Refused))]
    public void AnythingElse_IsNot(string what, string channel, byte[] envelope)
        => Assert.False(Reads(envelope, channel), what);
}
