namespace RelayMessenger.Server.Services.History.Services;

/// <summary>Who is asking: the token's proven key (base64) and its node. Trust is the controller's policy, not the caller's.</summary>
public sealed record HistoryCaller(string Key, uint Node);
