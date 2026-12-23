namespace RelayMessenger.Server.Services.Common.Options;

/// <summary>The <c>Services</c> configuration section, shared by every module.</summary>
public sealed class ServicesOptions
{
    public const string Section = "Services";

    /// <summary>Web app origins allowed (CORS and the origin middleware; <c>/hub</c> included). Empty refuses every browser.</summary>
    public string[] AllowedOrigins { get; set; } = [];

    /// <summary>The relay's endpoint for Relay Services: <c>ws(s)://host:5002/msh</c>.</summary>
    public string RelayUrl { get; set; } = "";

    /// <summary>The root topic after <c>msh/</c> (e.g. <c>US</c>).</summary>
    public string Region { get; set; } = "";

    /// <summary>
    /// The private key for the relay, base64 X25519 (32 bytes). A secret. Empty: the one in <c>relay.key</c> in <see cref="StateDirectory"/>, which is made
    /// at the first start.
    /// </summary>
    public string PrivateKey { get; set; } = "";

    /// <summary>Where state files live (<c>relay.key</c>, <c>approvals.json</c>, <c>subscriptions.json</c>); relative to the content root.</summary>
    public string StateDirectory { get; set; } = ".";
}
