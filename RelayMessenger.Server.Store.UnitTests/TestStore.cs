using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.History.Storage.Remote;

namespace RelayMessenger.Server.Store.UnitTests;

/// <summary>The real store app on an in-memory server. History's tests run against it too (they link this file).</summary>
internal sealed class TestStore : IDisposable
{
    private readonly WebApplication _app;

    private TestStore(WebApplication app) => _app = app;

    public static TestStore Start(string key = "", int maxPackets = 50_000)
    {
        var app = Build(new() { [Program.KeySetting] = key, [HistoryEndpoints.MaxPacketsKey] = maxPackets.ToString() });
        app.StartAsync().GetAwaiter().GetResult();
        return new TestStore(app);
    }

    // Without watching its settings files: a watcher for each of these many stores would run out of the machine's.
    public static WebApplication Build(Dictionary<string, string?> settings) => Program.Build(["--hostBuilder:reloadConfigOnChange=false"], b =>
    {
        b.Configuration.AddInMemoryCollection(settings);
        b.WebHost.UseTestServer();
        b.Logging.ClearProviders();
    });

    public HttpClient Client() => _app.GetTestClient();

    /// <summary>The way to this store, for a client that puts something of its own in between.</summary>
    public HttpMessageHandler Handler() => _app.GetTestServer().CreateHandler();

    public RemoteHistoryRepository Repository(string? key) => new(Client(), key);

    public void Dispose() => ((IDisposable)_app).Dispose();
}
