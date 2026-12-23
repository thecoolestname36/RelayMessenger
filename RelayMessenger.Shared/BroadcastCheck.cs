namespace RelayMessenger.Shared;

/// <summary>
/// The question the relay asks Relay Services before it passes on what a web app sends on <c>msh/</c> (docs/approvals-contract.md §3):
/// <c>POST</c> <see cref="Route"/>, <c>Authorization: Bearer {shared key}</c>, JSON. One packet, one question. It carries what stands
/// in the clear, never a payload, a PSK or a private key.
/// </summary>
public static class BroadcastCheck
{
    /// <summary>On an endpoint of Relay Services on the LAN. It takes the shared key only, and no request that has an <c>Origin</c>.</summary>
    public const string Route = "/internal/v1/broadcast/check";
}

/// <summary>
/// One of two forms. A packet on a channel's topic, to everyone or to one node: <paramref name="Channel"/> (its name) and
/// <paramref name="Hash"/>. A sealed message to one person: <paramref name="From"/>, the <b>public</b> key the session proved at its
/// login (64 lower-case hex), never anything the packet claims, and <paramref name="To"/>, the recipient's node (<c>!xxxxxxxx</c>),
/// because a Meshtastic packet names its recipient by nothing else.
/// </summary>
public sealed record BroadcastQuestion(string? Channel = null, int? Hash = null, string? From = null, string? To = null);

/// <summary>The answer. Anything but a 200 with <paramref name="Allowed"/> in it is no answer, and no answer is a no.</summary>
public sealed record BroadcastAnswer(bool? Allowed);
