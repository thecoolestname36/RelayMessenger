namespace RelayMessenger.Shared;

// The push service's HTTP contract (JSON, camelCase; docs/push-notifications-poc-plan.md "Contracts"), shared by the
// service and the web client. Encodings: Key (X25519 public key), Challenge, Answer and Proof are standard base64;
// P256dh and Auth (the browser's subscription keys) and the VAPID PublicKey are base64url. A deserialized request may
// hold nulls whatever the types say: the service checks every field.

/// <summary><c>GET /vapid</c>.</summary>
public sealed record PushVapidResponse(string PublicKey);

/// <summary><c>GET /challenge</c>: stateless, valid one minute. <paramref name="Id"/> is also the identity proof's client id.</summary>
public sealed record PushChallengeResponse(string Id, string Challenge);

/// <summary>One channel a browser asks for: its name, <see cref="PushProof"/> of its PSK and the challenge, and its ApiKey.</summary>
public sealed record PushChannelProof(string Name, string Proof, string ApiKey);

/// <summary><c>POST /check</c>.</summary>
public sealed record PushCheckRequest(string Key, string Id, string Answer, IReadOnlyList<PushChannelProof> Channels);

/// <summary>Channel name → <see cref="PushResults.Allowed"/> or <see cref="PushResults.Unlisted"/>.</summary>
public sealed record PushCheckResponse(IReadOnlyDictionary<string, string> Results);

/// <summary><c>POST /subscribe</c>: replaces the channel set of (key, endpoint); an empty set removes the endpoint.</summary>
public sealed record PushSubscribeRequest(string Key, string Id, string Answer, string Endpoint, string P256dh, string Auth,
    IReadOnlyList<PushChannelProof> Channels);

/// <summary>Channel names the service took and refused.</summary>
public sealed record PushSubscribeResponse(IReadOnlyList<string> Accepted, IReadOnlyList<string> Rejected);

/// <summary><c>POST /unsubscribe</c> (answers 204).</summary>
public sealed record PushUnsubscribeRequest(string Key, string Id, string Answer, string Endpoint);

/// <summary>What a push carries (RFC 8291 encrypted): the kind and the channel name only, never text, sender or node.</summary>
public sealed record PushPayload(int V, string Kind, string Channel);

public static class PushResults
{
    public const string Allowed = "allowed";
    public const string Unlisted = "unlisted";

    /// <summary>The only <see cref="PushPayload.Kind"/> of the POC.</summary>
    public const string TextKind = "text";
}
