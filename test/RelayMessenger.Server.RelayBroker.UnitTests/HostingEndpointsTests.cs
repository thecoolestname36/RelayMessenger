using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.RelayBroker.Hosting;

namespace RelayMessenger.Server.RelayBroker.UnitTests;

public class HostingEndpointsTests
{
    [Theory]
    [InlineData("http://*:1883", "http", "*", 1883)]
    [InlineData("https://+:443", "https", "+", 443)]
    [InlineData("http://localhost:5000", "http", "localhost", 5000)]
    [InlineData("http://[::1]:5000", "http", "::1", 5000)]
    [InlineData("HTTP://192.168.1.5:8080/", "http", "192.168.1.5", 8080)]
    [InlineData("https://relay.example.com", "https", "relay.example.com", 443)] // no port: the scheme's default, as Kestrel binds it
    [InlineData("http://*", "http", "*", 80)]
    public void ParsesKestrelUrls(string url, string scheme, string host, int port)
        => Assert.Equal(new HostedEndpoint("X", scheme, host, port), HostingEndpoints.Parse("X", url));

    [Theory]
    [InlineData("http://*:abc")]
    [InlineData("ftp://*:21")]
    [InlineData("http://unix:/tmp/s.sock")]
    [InlineData("1883")]
    public void UnusableUrlStopsStartup(string url)
        => Assert.Contains("Radio", Assert.Throws<InvalidOperationException>(() => HostingEndpoints.Parse("Radio", url)).Message);

    [Fact]
    public void RadioPortComesFromTheRadioEndpoint_MinusOneWithout()
    {
        var with = Config(("Kestrel:Endpoints:Web:Url", "http://localhost:5000"), ("Kestrel:Endpoints:Radio:Url", "http://*:1884"));
        Assert.Equal(1884, HostingEndpoints.RadioPort(HostingEndpoints.Read(with)));
        var without = Config(("Kestrel:Endpoints:Web:Url", "http://localhost:5000"));
        Assert.Equal(-1, HostingEndpoints.RadioPort(HostingEndpoints.Read(without)));
    }

    [Fact]
    public void ServicesPortComesFromTheServicesEndpoint_AndIsItsOwn()
    {
        (string, string)[] others = [("Kestrel:Endpoints:Web:Url", "http://localhost:5000"), ("Kestrel:Endpoints:Radio:Url", "http://*:1883")];
        Assert.Equal(-1, HostingEndpoints.ServicesPort(HostingEndpoints.Read(Config(others))));
        Assert.Equal(5002, HostingEndpoints.ServicesPort(HostingEndpoints.Read(Config([.. others, ("Kestrel:Endpoints:Services:Url", "http://192.168.1.11:5002")]))));
        // On another address it would bind, and the relay could not tell who may log in.
        foreach (var taken in new[] { "http://192.168.1.11:5000", "http://192.168.1.11:1883" })
            Assert.Contains("port", Assert.Throws<InvalidOperationException>(() => HostingEndpoints.Read(Config([.. others, ("Kestrel:Endpoints:Services:Url", taken)]))).Message);
        Assert.Contains("Services", Assert.Throws<InvalidOperationException>(() => HostingEndpoints.Parse("Services", "http://unix:/tmp/s.sock")).Message);
    }

    /// <summary>Kestrel binds a changed endpoint while the relay runs, so the port that says who may log in changes with it.</summary>
    [Fact]
    public void ThePorts_FollowTheSettings_AndStayAsTheyWereForOnesThatCannotBeUsed()
    {
        var configuration = Config(("Kestrel:Endpoints:Radio:Url", "http://*:1883"), ("Kestrel:Endpoints:Services:Url", "http://*:5002"));
        var ports = new EndpointPorts(configuration);
        var log = new CapturingLogger();
        using var following = ports.Follow(log);
        void Change(string name, string url) { configuration[$"Kestrel:Endpoints:{name}:Url"] = url; ((IConfigurationRoot)configuration).Reload(); }

        Change("Services", "http://*:5003");
        Assert.Equal((1883, 5003), (ports.Radio, ports.Services));
        Change("Radio", "http://*:5003"); // the same port: nobody could tell who may log in
        Assert.Equal((1883, 5003), (ports.Radio, ports.Services));
        Assert.Contains(log.Snapshot(), l => l.Level == LogLevel.Error && l.Text.Contains("5003"));
        Change("Radio", "http://*:1884");
        Assert.Equal((1884, 5003), (ports.Radio, ports.Services));
        Assert.Throws<InvalidOperationException>(() => new EndpointPorts(Config(("Kestrel:Endpoints:Radio:Url", "http://unix:/tmp/s.sock"))));
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("*", false)]
    [InlineData("192.168.1.5", false)]
    public void LoopbackDetection(string host, bool loopback)
        => Assert.Equal(loopback, new HostedEndpoint("Web", "http", host, 5000).IsLoopback);

    private static IConfiguration Config(params (string, string)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Item1, v.Item2))).Build();
}
