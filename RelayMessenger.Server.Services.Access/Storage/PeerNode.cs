using System.Globalization;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Storage;

/// <summary>
/// The node number of one of the two people of a message conversation, where it does not follow from their key: a radio before firmware 2.8
/// takes it from its hardware address. It belongs to that key (<paramref name="Key"/>, 64 lower-case hex) and to nobody else, and it counts
/// only once an admin, who sees it, has approved it.
/// </summary>
internal sealed record PeerNode(string Key, uint Node)
{
    public override string ToString() => IdentityKeys.NodeText(Node);

    /// <summary>Whether this can be the number of one of the two people of <paramref name="message"/>.</summary>
    public bool FitsIn(KeyedConversationId message) => message.IsMessage && (Key == message.KeyLo || Key == message.KeyHi) && MeshNodeNumber.IsUsable(Node);

    /// <summary>Reads a node number, <c>!</c> and 8 hex digits.</summary>
    public static bool TryReadNode(string? text, out uint node)
    {
        node = 0;
        return text is { Length: 9 } && text[0] == '!' && uint.TryParse(text.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out node);
    }
}
