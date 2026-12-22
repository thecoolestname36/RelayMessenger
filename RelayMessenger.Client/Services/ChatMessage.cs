using RelayMessenger.Client.Services.Direct;

namespace RelayMessenger.Client.Services;

/// <summary>
/// A text message shown in chat (inbound or outbound). <paramref name="RelayMs"/>: the relay time (Unix ms) it arrived with;
/// ours carry the relay-clock stamp they were sent with (they never come back to us live). Null when unknown.
/// <paramref name="Mode"/>: how a DM travelled (<see cref="DeliveryMode.Direct"/> on <c>web/</c>); a message saved without one is Broadcast.
/// <paramref name="Receipt"/>: what the other person's device said about our DM.
/// <paramref name="ReplyId"/>: the id of the message of the same conversation it answers (Meshtastic's <c>reply_id</c>), 0 for none;
/// with <paramref name="IsReaction"/> it is a reaction to that message and <paramref name="Text"/> is the emoji
/// (docs/reactions-plan.md). A reaction is never drawn as a bubble: it shows under its message.
/// </summary>
public sealed record ChatMessage(
    uint PacketId,
    uint From,
    uint To,
    string FromName,
    string Text,
    string? Channel,
    bool IsDirect,
    bool IsOutgoing,
    DateTime TimestampUtc,
    long? RelayMs = null,
    DeliveryMode Mode = DeliveryMode.Broadcast,
    Receipt Receipt = Receipt.None,
    uint ReplyId = 0,
    bool IsReaction = false)
{
    /// <summary>Their device said that it could not take it: it can be sent again.</summary>
    public bool NotReceived => Receipt.IsRefusal();
}
