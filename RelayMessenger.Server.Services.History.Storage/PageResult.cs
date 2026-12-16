namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>A repository page: packets newest first; <paramref name="More"/> when the limit cut it short.</summary>
public sealed record PageResult(IReadOnlyList<StoredPacket> Packets, bool More);
