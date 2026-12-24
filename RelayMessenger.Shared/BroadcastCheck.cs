namespace RelayMessenger.Shared;

/// <summary>
/// The question the relay asks Relay Services before it passes on what a web app sends on <c>msh/</c> (docs/approvals-contract.md §3).
/// Relay Services opens a WebSocket to the relay for it (<see cref="Route"/>). The relay sends an <see cref="ApprovalChallenge"/>, Relay Services
/// proves its key with an <see cref="ApprovalLogin"/>, and after an <see cref="ApprovalReady"/> the relay sends a <see cref="BroadcastQuestion"/> for each packet and gets a <see cref="BroadcastAnswer"/> with the same id, all as JSON text. One packet, one
/// question. It carries what stands in the clear, never a payload, a PSK or a private key.
/// </summary>
public static class BroadcastCheck
{
    /// <summary>Beside <c>/msh</c>, on the relay's endpoint for Relay Services and on no other.</summary>
    public const string Route = "/approval";

    /// <summary>
    /// What the proof of the key is bound to here, in place of an MQTT client id. The proof has a label of its own as well
    /// (<see cref="RelayIdentityProof.LoginTo.RelayApproval"/>): an answer given here opens no MQTT session, whatever its client id, and none
    /// given there opens this.
    /// </summary>
    public const string LoginName = "approval";

    /// <summary>The longest message in either direction, in bytes. A Meshtastic channel name is far shorter.</summary>
    public const int MaxMessageLength = 4_096;
}

/// <summary>The relay's first message: <see cref="RelayIdentityProof.CreateChallenge"/>, base64.</summary>
public sealed record ApprovalChallenge(string? Challenge);

/// <summary>The answer to it: the <b>public</b> key of Relay Services and <see cref="RelayIdentityProof.Answer"/>, both base64.</summary>
public sealed record ApprovalLogin(string? PublicKey, string? Answer);

/// <summary>The relay has checked the key. Without it the relay closes the connection.</summary>
public sealed record ApprovalReady(bool Ready);

/// <summary>
/// One of two forms. A packet on a channel's topic, to everyone or to one node: <paramref name="Channel"/> (its name) and
/// <paramref name="Hash"/>. A sealed message to one person: <paramref name="From"/>, the <b>public</b> key the session proved at its
/// login (64 lower-case hex), never anything the packet claims, and <paramref name="To"/>, the recipient's node (<c>!xxxxxxxx</c>),
/// because a Meshtastic packet names its recipient by nothing else. <paramref name="Id"/> counts the questions of one connection.
/// </summary>
public sealed record BroadcastQuestion(string? Channel = null, int? Hash = null, string? From = null, string? To = null, long? Id = null);

/// <summary>The answer to the question with that <paramref name="Id"/>. One without <paramref name="Allowed"/> is no answer, and no answer is a no.</summary>
public sealed record BroadcastAnswer(bool? Allowed, long? Id = null);
