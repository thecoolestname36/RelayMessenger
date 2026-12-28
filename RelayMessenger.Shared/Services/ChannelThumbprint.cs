using System.Security.Cryptography;
using System.Text;

namespace RelayMessenger.Shared.Services;

/// <summary>
/// A channel's Broadcast side as a hash (docs/conversation-modes-plan.md §6). Whoever asks for something for a channel that was only used Direct
/// sends it, because the server is not to learn the channel's name before that is on the air. It fixes what the other side is: a member who
/// names one later, with its certificate, is believed only when its thumbprint is this one. So nobody ties a side they made up, or another channel's,
/// to a channel an admin approved.
/// <para>
/// The id it is made from holds the channel's public signing key, which nobody can guess who does not have the channel's key. So it tells the
/// server nothing of the name.
/// </para>
/// </summary>
public static class ChannelThumbprint
{
    /// <summary>What the hashed bytes start with.</summary>
    public const string Label = "relaymessenger/broadcast-side/v1";

    /// <summary>Characters: SHA-256 as lower-case hex.</summary>
    public const int Length = 64;

    /// <summary>The thumbprint of a channel's Broadcast side. Throws for any other id.</summary>
    public static string Of(KeyedConversationId broadcast)
    {
        ArgumentNullException.ThrowIfNull(broadcast);
        if (broadcast.ChannelName is null) throw new ArgumentException("Only a channel's Broadcast side has a thumbprint.", nameof(broadcast));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Label + broadcast)));
    }

    /// <summary>True for the form of one. Never throws.</summary>
    public static bool IsValid(string? text) => text is { Length: Length } && ConversationId.IsLowerHex(text);
}
