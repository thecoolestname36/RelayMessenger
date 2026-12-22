namespace RelayMessenger.Server.Services.Access.Services;

/// <summary>One access request: who (key, node, the name they typed), for which module and chat, and when (Unix ms). <paramref name="Proof"/>: a channel's member certificate (null for a DM).</summary>
internal sealed record PendingRequest(string Key, uint Node, string Label, string Module, string Subject, long AtMs, string? Proof);
