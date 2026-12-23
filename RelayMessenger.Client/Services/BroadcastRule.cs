using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>Whether something of ours may go on the air (<see cref="BroadcastRule"/>, <see cref="MeshGate"/>).</summary>
public enum MeshPass
{
    Allowed,
    /// <summary>The user does not send on Broadcast there; at the gate also: it is not ours, or not well-formed.</summary>
    Refused,
    /// <summary>The user sends on Broadcast there, but this relay asks for an approval and there is none.</summary>
    NotApproved,
}

/// <summary>
/// Whether what this app sends in a conversation may go on the air (docs/conversation-modes-plan.md §4.4): the user sends on Broadcast there
/// and, on a relay that asks for it (<see cref="IMqttService.BroadcastNeedsApproval"/>), an admin has approved the conversation. It holds for
/// what the user writes and for what the app would answer by itself. One rule, asked twice: by the router before it builds a packet, and by
/// <see cref="MeshGate"/> before one leaves.
/// </summary>
/// <param name="approvals">Asked for late: what is behind it is made after the MQTT service, which holds a gate. Null: nothing is approved.</param>
public sealed class BroadcastRule(ChannelService channels, DeliveryModeService delivery, Func<IApprovalStates?> approvals)
{
    /// <param name="needsApproval">This relay asks for an admin's approval.</param>
    public MeshPass Judge(ConversationKey conversation, bool needsApproval)
    {
        var channel = conversation.DirectNode is null ? channels.Find(conversation.Channel) : null;
        var mode = conversation.DirectNode is { } peer ? delivery.ModeOf(peer) : channel?.Mode ?? DeliveryMode.Direct;
        if (mode != DeliveryMode.Broadcast) return MeshPass.Refused;
        // Before the number: that is the approval's, so it goes with it.
        if (!IsApproved(conversation, needsApproval)) return MeshPass.NotApproved;
        return channel is { Number: null } ? MeshPass.Refused : MeshPass.Allowed;
    }

    /// <summary>How far Broadcast is approved there; <see cref="ApprovalState.Unknown"/>, which is no approval, while nothing can tell.</summary>
    public ApprovalState ApprovalOf(ConversationKey conversation) => approvals()?.Get(ApprovalKinds.Broadcast, conversation) ?? ApprovalState.Unknown;

    /// <param name="needsApproval">This relay asks for an admin's approval.</param>
    public bool IsApproved(ConversationKey conversation, bool needsApproval) => !needsApproval || ApprovalOf(conversation) == ApprovalState.Approved;
}
