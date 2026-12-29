namespace RelayMessenger.Server.Services.Push.Options;

/// <summary>
/// The <c>Push</c> configuration section. The relay's address and region are <c>Services:RelayUrl</c> and <c>Services:Region</c>.
/// </summary>
public sealed class PushOptions
{
    /// <summary>Off by default: the module registers nothing (no controllers, no relay connection) until a host turns it on.</summary>
    public bool Enabled { get; set; }

    /// <summary>The VAPID contact (RFC 8292): a <c>mailto:</c> or <c>https:</c> address.</summary>
    public string VapidSubject { get; set; } = "";

    public VapidOptions Vapid { get; set; } = new();

    /// <summary>
    /// Push endpoint origins allowed beside the browser vendors' (e.g. <c>http://127.0.0.1:5199</c>), exact scheme, host and
    /// port. Empty in every committed file: it is for a local regression run's fake push service only.
    /// </summary>
    public string[] ExtraEndpointOrigins { get; set; } = [];
}
