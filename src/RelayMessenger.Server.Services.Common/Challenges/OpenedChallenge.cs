namespace RelayMessenger.Server.Services.Common.Challenges;

/// <summary>A challenge re-derived from its id: the one-time X25519 private key and the 64-byte challenge (public key ‖ nonce).</summary>
public sealed record OpenedChallenge(byte[] OneTimePrivateKey, byte[] Challenge);
