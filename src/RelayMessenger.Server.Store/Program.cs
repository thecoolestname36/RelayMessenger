using System.Security.Cryptography;
using System.Text;

namespace RelayMessenger.Server.Store;

/// <summary>
/// The store (docs/store-plan.md): keeps in memory what Relay Services must not lose when it restarts; today the History
/// module's packets (<see cref="HistoryEndpoints"/>). Nothing is written to disk: a restart of this process empties it. Only
/// Relay Services calls it, over the LAN.
/// <para>
/// RADIO SAFETY (fundamental): this process has no MQTT client and never connects to the relay. A stored packet leaves only
/// in the answer to History, which sends it on only as its HTTPS response to a proven client.
/// </para>
/// An explicit, namespaced entry point, so a test project can reference it beside the other hosts.
/// </summary>
public sealed class Program
{
    /// <summary>
    /// The shared secret callers send as <c>Authorization: Bearer</c> (<c>Store:Key</c>, the same setting in Relay Services).
    /// Empty: every caller that reaches the port is let in.
    /// </summary>
    public const string KeySetting = "Store:Key";

    private Program() { }

    public static int Main(string[] args)
    {
        Build(args).Run();
        return 0;
    }

    /// <summary>The whole app; <paramref name="configure"/> lets a test change the server and the settings.</summary>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        // As the relay and Relay Services: a git-ignored appsettings.Local.json, then environment variables and the command line.
        builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);
        builder.Configuration.AddEnvironmentVariables();
        builder.Configuration.AddCommandLine(args);
        configure?.Invoke(builder);

        var key = builder.Configuration[KeySetting] ?? "";
        if (key.Any(c => c is <= ' ' or > '~')) throw new InvalidOperationException($"{KeySetting} must be printable ASCII without spaces.");
        builder.Services.AddHistoryStore(builder.Configuration);

        var app = builder.Build();
        if (key.Length > 0) RequireKey(app, key);
        else app.Logger.LogWarning("{Setting} is empty: whoever reaches this port can read, add and delete what is stored.", KeySetting);
        app.MapHistoryStore();
        return app;
    }

    private static void RequireKey(WebApplication app, string key)
    {
        var expected = Encoding.UTF8.GetBytes("Bearer " + key);
        app.Use((context, next) =>
        {
            var given = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString());
            if (CryptographicOperations.FixedTimeEquals(given, expected)) return next(context);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        });
    }
}
