namespace RelayMessenger.Server.Services.Common.Options;

/// <summary>The <c>Services</c> configuration section, shared by every module.</summary>
public sealed class ServicesOptions
{
    public const string Section = "Services";

    /// <summary>Web app origins allowed (CORS and the origin middleware; <c>/hub</c> included). Empty refuses every browser.</summary>
    public string[] AllowedOrigins { get; set; } = [];

    /// <summary>The relay: <c>ws(s)://host/msh</c> or <c>mqtt://host:1883</c>.</summary>
    public string RelayUrl { get; set; } = "";

    /// <summary>The root topic after <c>msh/</c> (e.g. <c>US</c>).</summary>
    public string Region { get; set; } = "";

    /// <summary>Where state files live (<c>access.json</c>, <c>history.json</c>, <c>push.json</c>, <c>subscriptions.json</c>); relative to the content root.</summary>
    public string StateDirectory { get; set; } = ".";
}
