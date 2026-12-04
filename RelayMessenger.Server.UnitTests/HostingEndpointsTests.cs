using Microsoft.Extensions.Configuration;
using Xunit;
using RelayMessenger.Server.Hosting;

namespace RelayMessenger.Server.UnitTests;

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
