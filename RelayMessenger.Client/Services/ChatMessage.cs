using RelayMessenger.Client.Services.Direct;

namespace RelayMessenger.Client.Services;

/// <summary>
/// A text message shown in chat (inbound or outbound). <paramref name="RelayMs"/>: the relay time (Unix ms) it arrived with;
/// ours carry the relay-clock stamp they were sent with (they never come back to us live). Null when unknown.
/// <paramref name="Mode"/>: how it travelled, in a DM and in a channel alike (<see cref="DeliveryMode.Direct"/> on <c>web/</c>).
/// <paramref name="Refused"/>: ours was meant for Broadcast, and why that was refused: with <see cref="DeliveryMode.Direct"/> it went to
/// the web apps instead, else it went nowhere (docs/conversation-modes-plan.md §4.5). <paramref name="OnWeb"/>: the web apps have it since a
/// refusal, also while it is sent on Broadcast again, so it never goes there twice.
/// <paramref name="Receipt"/>: what the other person's device said about our DM.
/// <paramref name="ReplyId"/>: the id of the message of the same conversation it answers (Meshtastic's <c>reply_id</c>), 0 for none;
/// with <paramref name="IsReaction"/> it is a reaction to that message and <paramref name="Text"/> is the emoji
/// (docs/reactions-plan.md). A reaction is never drawn as a bubble: it shows under its message.
/// <paramref name="IsLinkNote"/>: no message, but the line that somebody shared a link to the channel (docs/history-link-plan.md); it has no text.
/// </summary>
public sealed record ChatMessage(
    uint PacketId,
    uint From,
    uint To,
    string FromName,
    string Text,
    string? Channel,
    bool IsMessage,
    bool IsOutgoing,
    DateTime TimestampUtc,
    long? RelayMs = null,
    DeliveryMode Mode = DeliveryMode.Broadcast,
    Receipt Receipt = Receipt.None,
    uint ReplyId = 0,
    bool IsReaction = false,
    BroadcastRefusal Refused = BroadcastRefusal.None,
    bool OnWeb = false,
    bool IsLinkNote = false)
{
    /// <summary>Their device said that it could not take it: it can be sent again.</summary>
    public bool NotReceived => Receipt.IsRefusal();

    /// <summary>It was meant for Broadcast and went Direct, because Broadcast was refused.</summary>
    public bool FellBack => Refused != BroadcastRefusal.None && Mode == DeliveryMode.Direct;
}
