namespace RelayMessenger.Server.Services.Access.Services;

/// <summary>One access request: who (key, node, the name they typed), for which module and chat, and when (Unix ms).</summary>
internal sealed record PendingRequest(string Key, uint Node, string Label, string Module, string Subject, long AtMs);
