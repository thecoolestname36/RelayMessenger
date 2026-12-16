namespace RelayMessenger.Server.Services.Push.Storage;

/// <summary>A channel a browser proved the key of: its name and the conversation (<c>ch:{hash}:{keyId}:{name}</c>) the proof matched.</summary>
public sealed record StoredChannel(string Name, string Conversation);
