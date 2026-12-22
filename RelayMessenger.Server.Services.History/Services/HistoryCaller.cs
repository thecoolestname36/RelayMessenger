namespace RelayMessenger.Server.Services.History.Services;

/// <summary>Who is asking: the token's proven identity key (base64). Trust is the controller's policy, not the caller's.</summary>
public sealed record HistoryCaller(string Key)
{
    /// <summary>The key's 32 bytes (the token carries a proven key, so this is well-formed).</summary>
    public byte[] KeyBytes => Convert.FromBase64String(Key);
}
