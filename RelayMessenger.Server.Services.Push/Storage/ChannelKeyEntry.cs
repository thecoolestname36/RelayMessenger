namespace RelayMessenger.Server.Services.Push.Storage;

/// <summary>The expanded AES key (16 or 32 bytes) of a push-leased channel. Never logged or returned.</summary>
public sealed record ChannelKeyEntry(string Conversation, byte[] Key);
