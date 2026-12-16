using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using RelayMessenger.Server.Services.History.Storage.Remote;

namespace RelayMessenger.Server.Store.UnitTests;

/// <summary>The real store app on an in-memory server.</summary>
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

    public static WebApplication Build(Dictionary<string, string?> settings) => Program.Build([], b =>
    {
        b.Configuration.AddInMemoryCollection(settings);
        b.WebHost.UseTestServer();
    });

    public HttpClient Client() => _app.GetTestClient();

    public RemoteHistoryRepository Repository(string? key) => new(Client(), key);

    public void Dispose() => ((IDisposable)_app).Dispose();
}
