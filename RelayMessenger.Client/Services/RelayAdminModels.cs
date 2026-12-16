namespace RelayMessenger.Client.Services;

/// <summary>The Admin section's data.</summary>
public sealed record AdminOverview(int MaxPackets, int TotalPackets, KeptChannelInfo[] Kept, ConversationUsage[] Usage,
    AccessRequestInfo[]? Requests = null, ApprovedInfo[]? Approved = null, LeaseInfo[]? Leases = null);

/// <summary>A pending access request: who (key base64, node <c>!xxxxxxxx</c> derived from the key, label), for what, when (Unix ms).</summary>
public sealed record AccessRequestInfo(string Key, string Node, string Label, string Conversation, long AtMs);

/// <summary>An approved identity: who approved it and when, and how many leases it holds.</summary>
public sealed record ApprovedInfo(string Key, string Node, string Label, string By, long AtMs, int Leases);

/// <summary>A lease: the conversation, its owner (node and key) and when it started.</summary>
public sealed record LeaseInfo(string Conversation, string Owner, string OwnerKey, long AtMs);

/// <summary>A kept channel: who (admin node id, e.g. <c>!0a0b0c0d</c>) kept it and when (Unix ms).</summary>
public sealed record KeptChannelInfo(string Conversation, string By, long AtMs);

/// <summary>Storage used by one conversation: packets, of which untrusted, and the stored time range (Unix ms).</summary>
public sealed record ConversationUsage(string Conversation, int Packets, int Untrusted, long? OldestMs, long? NewestMs);
