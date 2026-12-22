namespace RelayMessenger.Client.Services.History;

/// <summary>
/// A hole to read: relay time <paramref name="After"/> (exclusive) to <paramref name="Before"/> (inclusive; null = now,
/// fixed when the hole starts), for these conversations. <paramref name="Id"/> has no colon.
/// </summary>
public sealed record HoleSpec(string Id, long After, long? Before, string[] Conversations);

/// <summary>
/// Progress of a stream. A hole starts: <paramref name="Hole"/> + <paramref name="AsOfMs"/> (its top). A hole is finished:
/// <paramref name="Hole"/> + <paramref name="Done"/>.
/// </summary>
public sealed record StreamMarker(string Stream, string? Hole = null, long? AsOfMs = null, bool Done = false);

/// <summary>Names one hole of one stream: <c>{stream}:{hole}</c>.</summary>
public static class HoleTag
{
    public static string Format(string stream, string hole) => $"{stream}:{hole}";

    /// <summary>Splits at the first colon; false when either part is empty.</summary>
    public static bool TryParse(string? tag, out string stream, out string hole)
    {
        stream = hole = "";
        var i = tag?.IndexOf(':') ?? -1;
        if (i <= 0 || i == tag!.Length - 1) return false;
        stream = tag[..i];
        hole = tag[(i + 1)..];
        return true;
    }
}

/// <summary>
/// What Relay Services hold for one conversation. <paramref name="Stored"/>: kept or leased (history is being stored).
/// <paramref name="Kept"/>: an admin keeps it. <paramref name="Mine"/>: this identity holds a lease on it.
/// <paramref name="Request"/>: this identity's access request, one of <see cref="RelayMessenger.Shared.Services.AccessRequestStates"/> (null when none).
/// </summary>
public sealed record ConversationStatus(string Conversation, bool Stored, bool Kept, bool Mine = false, string? Request = null);
