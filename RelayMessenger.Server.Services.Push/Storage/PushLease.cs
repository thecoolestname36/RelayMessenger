namespace RelayMessenger.Server.Services.Push.Storage;

/// <summary>A channel push lease: who (identity key, base64) turned a channel's notifications on, and when (Unix ms).</summary>
public sealed record PushLease(string Conversation, string OwnerKey, long AtMs);
