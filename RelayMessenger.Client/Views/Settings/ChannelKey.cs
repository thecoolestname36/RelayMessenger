namespace RelayMessenger.Client.Views.Settings;

/// <summary>Human-readable description of a channel's PSK, shared by the channel list and editor.</summary>
internal static class ChannelKey
{
    public static string Describe(string? psk)
    {
        if (string.IsNullOrWhiteSpace(psk)) return "No encryption";
        try
        {
            return Convert.FromBase64String(psk.Trim()).Length switch
            {
                0 => "No encryption",
                1 => psk.Trim() == RelayMessenger.Client.Services.ChannelService.DefaultPsk ? "Default key" : "Simple key",
                16 => "AES-128 key",
                32 => "AES-256 key",
                _ => "Custom key",
            };
        }
        catch (FormatException) { return "Invalid key"; }
    }
}
