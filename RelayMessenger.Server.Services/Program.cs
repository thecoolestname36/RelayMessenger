using RelayMessenger.Server.Services.Access;
using RelayMessenger.Server.Services.Common;
using RelayMessenger.Server.Services.History;
using RelayMessenger.Server.Services.Push;

namespace RelayMessenger.Server.Services;

/// <summary>
/// The Relay Services host (docs/relay-services-plan.md §2): only composes Common and the modules. An explicit, namespaced
/// entry point, so a test project can reference it beside the relay.
/// </summary>
public sealed class Program
{
    private Program() { }

    public static int Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        // Secrets stay out of git: the modules' relay service accounts (History:Relay, Push:Relay), the relay's key (Access:RelayKey),
        // the store's (Store:Key), VAPID keys and the like go in a
        // git-ignored appsettings.Local.json next to the host (dotnet publish copies it) or in environment variables.
        builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);
        // Environment variables and the command line still win over that file, as they do over appsettings*.json (a deploy, or
        // the regression stack's Access__AdminKeys__0, must not be overridden by a developer's local file).
        builder.Configuration.AddEnvironmentVariables();
        builder.Configuration.AddCommandLine(args);

        // Options are validated at start-up (ValidateOnStart in each registration): a bad value stops the host with a clear message.
        builder.Services
            .AddServicesCommon(builder.Configuration)
            .AddAccessModule(builder.Configuration)
            .AddHistoryModule(builder.Configuration)
            .AddPushModule(builder.Configuration);
        builder.Services.AddOpenApi(); // served in Development only (below)

        var app = builder.Build();
        app.UseServicesCommon();
        if (app.Environment.IsDevelopment()) app.MapOpenApi();
        app.Run();
        return 0;
    }
}
