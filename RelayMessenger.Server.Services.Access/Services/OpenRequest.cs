using RelayMessenger.Server.Services.Access.Storage;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Services;

/// <summary>
/// A request no admin has answered yet: which service, the sides the asker named and proved (<see cref="Services.Sides"/>), who (key, node, the
/// name they typed), when (Unix ms, no two alike: it names the request), for a channel's Broadcast the number they selected, and for a message's the other person's node number,
/// when it is not the one of their key. <paramref name="Thumbprint"/>: for a channel named by its Direct side alone, what its other side is.
/// </summary>
internal sealed record OpenRequest(string What, IReadOnlyList<KeyedConversationId> Sides, string Key, uint Node, string Label, long AtMs, int? Number,
    PeerNode? PeerNode, string? Thumbprint)
{
    /// <summary>The label as shown to the admin: control characters removed, trimmed, at most <see cref="ServicesLimits.MaxLabelLength"/> characters.</summary>
    public static string CleanLabel(string? label)
    {
        if (string.IsNullOrEmpty(label)) return "";
        var text = new string(label.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return text.Length > ServicesLimits.MaxLabelLength ? text[..ServicesLimits.MaxLabelLength].TrimEnd() : text;
    }
}
