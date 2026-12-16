using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>A channel an admin keeps: who kept it (node <c>!xxxxxxxx</c>) and when (Unix ms, this host's clock).</summary>
public sealed record KeptChannel(KeyedConversationId Conversation, string By, long AtMs);
