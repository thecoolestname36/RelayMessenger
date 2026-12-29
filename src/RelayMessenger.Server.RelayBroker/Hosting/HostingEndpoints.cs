using System.Net;
using Microsoft.Extensions.Primitives;

namespace RelayMessenger.Server.RelayBroker.Hosting;

/// <summary>One configured Kestrel endpoint (<c>Kestrel:Endpoints:{Name}</c>), as far as the relay needs to know it.</summary>
public sealed record HostedEndpoint(string Name, string Scheme, string Host, int Port)
{
    /// <summary>The named endpoint that carries raw MQTT for radios; every other endpoint speaks HTTP (<c>/msh</c>).</summary>
    public bool IsRadio => string.Equals(Name, HostingEndpoints.RadioEndpointName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The named endpoint for Relay Services alone: no other login works there, and theirs works on no other.</summary>
    public bool IsServices => string.Equals(Name, HostingEndpoints.ServicesEndpointName, StringComparison.OrdinalIgnoreCase);

    public bool IsHttps => string.Equals(Scheme, "https", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for <c>localhost</c> and loopback IP addresses; <c>*</c>, <c>+</c> and LAN addresses are reachable from the network.</summary>
    public bool IsLoopback => Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(Host, out var ip) && IPAddress.IsLoopback(ip));
}

/// <summary>
/// The ports by which the relay tells who may log in, as the settings have them now. Kestrel binds a changed endpoint while the relay runs
/// (<c>reloadOnChange</c>), so these are read again as well. Settings that cannot be used leave them as they were.
/// </summary>
public sealed class EndpointPorts
{
    private readonly IConfiguration _configuration;
    private volatile IReadOnlyList<HostedEndpoint> _endpoints;

    /// <summary>Throws on settings that cannot be used, so the relay does not start with them.</summary>
    public EndpointPorts(IConfiguration configuration)
    {
        _configuration = configuration;
        _endpoints = HostingEndpoints.Read(configuration);
    }

    public IReadOnlyList<HostedEndpoint> Endpoints => _endpoints;
    public int Radio => HostingEndpoints.RadioPort(_endpoints);
    public int Services => HostingEndpoints.ServicesPort(_endpoints);

    /// <summary>Reads them again at each change of the settings, until the result is disposed.</summary>
    public IDisposable Follow(ILogger logger) => ChangeToken.OnChange(_configuration.GetReloadToken, () =>
    {
        try
        {
            var next = HostingEndpoints.Read(_configuration);
            if (next.SequenceEqual(_endpoints)) return;
            _endpoints = next;
            HostingEndpoints.Log(next, logger);
        }
        catch (InvalidOperationException ex) { logger.LogError("The changed endpoints cannot be used, the relay goes on with those it had: {Reason}", ex.Message); }
    });
}

/// <summary>
/// Reads the standard Kestrel endpoint settings (<c>Kestrel:Endpoints</c>) so the relay can classify radio connections
/// and log what it listens on. Kestrel itself binds the endpoints and does all TLS (certificates, reload); this class
/// only reads the same configuration, it never opens a socket or touches a certificate.
/// </summary>
public static class HostingEndpoints
{
    /// <summary>Name of the Kestrel endpoint that speaks raw MQTT to radios. Without it there is no radio listener.</summary>
    public const string RadioEndpointName = "Radio";

    /// <summary>Name of the Kestrel endpoint for Relay Services. A firewall can keep it to their machine, and no tunnel leads to it.</summary>
    public const string ServicesEndpointName = "Services";

    public static IReadOnlyList<HostedEndpoint> Read(IConfiguration configuration)
    {
        var list = new List<HostedEndpoint>();
        foreach (var section in configuration.GetSection("Kestrel:Endpoints").GetChildren())
        {
            var url = section["Url"];
            if (string.IsNullOrWhiteSpace(url)) continue; // Kestrel itself rejects an endpoint without a Url
            list.Add(Parse(section.Key, url));
        }
        // The port tells the relay who may log in on a connection, so this one's must be its own.
        if (list.FirstOrDefault(e => e.IsServices) is { } services && list.FirstOrDefault(e => e != services && e.Port == services.Port) is { } other)
            throw new InvalidOperationException($"Kestrel endpoints '{services.Name}' and '{other.Name}' have the same port {services.Port}: the endpoint for Relay Services needs one of its own.");
        return list;
    }

    /// <summary>The port of the radio endpoint, or -1 when none is configured (<see cref="Read"/> already refused an unusable URL).</summary>
    public static int RadioPort(IReadOnlyList<HostedEndpoint> endpoints)
        => endpoints.FirstOrDefault(e => e.IsRadio)?.Port ?? -1;

    /// <summary>The port of the endpoint for Relay Services, or -1 when none is configured.</summary>
    public static int ServicesPort(IReadOnlyList<HostedEndpoint> endpoints)
        => endpoints.FirstOrDefault(e => e.IsServices)?.Port ?? -1;

    /// <summary>
    /// Reads one endpoint URL with Kestrel's own parser (<see cref="BindingAddress.Parse"/>), so the relay understands it
    /// exactly as Kestrel binds it: wildcard hosts (<c>*</c>, <c>+</c>), IPv6 in brackets, and the scheme's default port
    /// when none is given (80 for http, 443 for https). Throws with a clear message for a URL Kestrel cannot use, or a
    /// radio or services endpoint without a TCP port (a Unix socket), so a typo stops the relay at start-up instead of silently
    /// misclassifying radios as browsers.
    /// </summary>
    public static HostedEndpoint Parse(string name, string url)
    {
        BindingAddress? address = null;
        try { address = BindingAddress.Parse(url.Trim()); }
        catch (FormatException) { }
        var scheme = address?.Scheme.ToLowerInvariant();
        var needsPort = new HostedEndpoint(name, "", "", 0) is { IsRadio: true } or { IsServices: true };
        // Kestrel's parser is lenient: "http://*:abc" reads as host "*:abc" on port 80. A colon outside IPv6 brackets is a typo.
        var badHost = address is null || address.Host.Length == 0 || (!address.IsUnixPipe && address.Host.Contains(':') && !address.Host.StartsWith('['));
        if (address is null || badHost || scheme is not ("http" or "https") || (needsPort && (address.IsUnixPipe || address.Port <= 0)))
            throw new InvalidOperationException(
                $"Kestrel endpoint '{name}' has an unusable Url '{url}': use http://host[:port] or https://host[:port] (host may be *, localhost or an IP address).");
        return new HostedEndpoint(name, scheme!, address.Host.Trim('[', ']'), address.Port);
    }

    /// <summary>Logs one line per endpoint, and a warning for each web endpoint that browsers on the network can reach over plain HTTP.</summary>
    public static void Log(IReadOnlyList<HostedEndpoint> endpoints, ILogger logger)
    {
        if (endpoints.Count == 0) logger.LogWarning("No Kestrel endpoints configured (Kestrel:Endpoints): the relay listens on the ASP.NET Core default URLs.");
        foreach (var e in endpoints)
        {
            logger.LogInformation("Endpoint {Name}: {Scheme} on {Address}:{Port} ({Kind}{Tls})", e.Name, e.Scheme, e.Host, e.Port,
                e.IsRadio ? "radio, raw MQTT" : e.IsServices ? "Relay Services only" : "web, HTTP + /msh WebSocket", e.IsHttps ? ", TLS" : "");
            if (!e.IsRadio && !e.IsServices && !e.IsHttps && !e.IsLoopback)
                logger.LogWarning("Web endpoint {Name} ({Address}:{Port}) is reachable from the network over plain HTTP: browsers on https pages need wss, " +
                                  "so put TLS on this endpoint (https Url + Certificate) or a proxy in front of it.", e.Name, e.Host, e.Port);
        }
    }
}
