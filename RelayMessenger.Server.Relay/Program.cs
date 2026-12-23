using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MQTTnet.AspNetCore;
using MQTTnet.Diagnostics.Logger;
using RelayMessenger.Server.Relay.Approval;
using RelayMessenger.Server.Relay.Broker;
using RelayMessenger.Server.Relay.Hosting;
using RelayMessenger.Server.Relay.Settings;

namespace RelayMessenger.Server.Relay;

/// <summary>
/// The MQTT relay (docs/relay-services-plan.md section 1): only the broker. An explicit, namespaced entry point (not
/// top-level statements), so the Services host suite can reference this assembly beside the host's without two global
/// <c>Program</c> types.
/// </summary>
public sealed class Program
{
    private Program() { }

    public static int Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        // Secrets stay out of git: the radio login (RelayAuth:Device) and the service accounts (RelayAuth:Services) go in a
        // git-ignored appsettings.Local.json next to the relay (dotnet publish copies it from the project folder), or in
        // RelayAuth__Device__Username / __Password and RelayAuth__Services__0__Username / __Password variables. So does Approval:Key.
        builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);
        // Environment variables and the command line still win over that file, as they do over appsettings*.json (a deploy
        // must not be overridden by a developer's local file).
        builder.Configuration.AddEnvironmentVariables();
        builder.Configuration.AddCommandLine(args);

        // All listening and TLS is Kestrel's own configuration (Kestrel:Endpoints, see Hosting in AGENTS.md). The only code is
        // "speak MQTT" on the endpoint named Radio; no Radio endpoint = no raw radio listener.
        var endpoints = HostingEndpoints.Read(builder.Configuration);
        builder.WebHost.ConfigureKestrel((context, options) =>
            options.Configure(context.Configuration.GetSection("Kestrel"), reloadOnChange: true)
                .Endpoint(HostingEndpoints.RadioEndpointName, e =>
                {
                    // Kestrel adds its TLS middleware only after this callback, i.e. behind the terminal MQTT handler, so for an
                    // https radio endpoint ask Kestrel to add it now (same options it built from the configured certificate). It then
                    // sees the endpoint already has TLS and does not add it twice.
                    if (e.IsHttps) e.ListenOptions.UseHttps(e.HttpsOptions);
                    e.ListenOptions.UsePacketSizeLimit().UseMqtt();
                }));
        // Connections on the radio port must log in as a radio; with no radio endpoint, only a username marks one (see ClientKinds).
        var devicePort = HostingEndpoints.RadioPort(endpoints);

        builder.Services.AddConnections(); // the /msh MQTT-over-WebSocket endpoint is a connection handler

        // Hosted MQTT broker (TCP keep-alive is not ours to set here: Kestrel owns the sockets, and MQTT has its own)
        builder.Services.AddSingleton<IMqttNetLogger, MqttLibraryLog>(); // before AddHostedMqttServer, which else logs nothing
        builder.Services.AddHostedMqttServer(optionsBuilder =>
        {
            optionsBuilder
                .WithoutDefaultEndpoint() // Kestrel manages the radio port via UseMqtt()
                .WithDefaultCommunicationTimeout(RelayGuards.ClientTimeout)
                .WithMaxPendingMessagesPerClient(2_000); // MQTTnet's default is 1000; a service account takes all of msh/#, and a full queue drops silently
        });

        builder.Services.AddOptions<RateLimitOptions>().Bind(builder.Configuration.GetSection(RateLimitOptions.SectionName));
        builder.Services.AddSingleton<PublishRateLimiter>();
        builder.Services.Configure<RelayAuthOptions>(builder.Configuration.GetSection(RelayAuthOptions.SectionName));
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<RelayClock>();
        // Relay Services is registered by its address alone, whether it is up or not. Without one this is a relay alone.
        var approval = builder.Configuration.GetSection(ApprovalOptions.SectionName);
        builder.Services.Configure<ApprovalOptions>(approval);
        var asksForApproval = (approval.Get<ApprovalOptions>() ?? new ApprovalOptions()).IsRegistered;
        if (asksForApproval) builder.Services.AddSingleton<IBroadcastApproval, HttpBroadcastApproval>();

        // WebSocket & Kestrel connection handler for MQTTnet
        builder.Services.AddMqttConnectionHandler();

        var app = builder.Build();

        // No HTTPS redirection: the operator decides per endpoint (plain HTTP behind a proxy/tunnel, or https with a certificate).
        HostingEndpoints.Log(endpoints, app.Logger);

        app.UseWebSockets();

        // Optional Origin allow-list for browser WebSockets (must run before the endpoint).
        var relayAuth = app.Services.GetRequiredService<IOptions<RelayAuthOptions>>().Value;
        // Without a radio login no radio can connect (RelayGuards refuses every device connection), so a missing login cannot
        // let anyone in as a device: warn instead of refusing to start.
        if (!relayAuth.Device.IsConfigured)
            app.Logger.LogWarning("No radio login configured (RelayAuth:Device): radios cannot connect.");
        if (relayAuth.Web.AllowedOrigins.Length == 0)
            app.Logger.LogWarning("RelayAuth:Web:AllowedOrigins is empty: any website may connect its visitors' browsers to /msh.");
        app.UseWebOriginCheck("/msh", relayAuth.Web.AllowedOrigins);

        // WebSocket endpoint for browser MQTT traffic
        // (not MapMqtt: it would take long polling and server-sent events too, and has no place for the size limit)
        var webSocketsOnly = new HttpConnectionDispatcherOptions { Transports = HttpTransportType.WebSockets };
        webSocketsOnly.WebSockets.SubProtocolSelector = MqttSubProtocolSelector.SelectSubProtocol;
        app.MapConnections("/msh", webSocketsOnly, connection => connection.UsePacketSizeLimit().UseMqtt());

        app.UseMqttServer(server =>
        {
            var guardsLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("RelayMessenger.Server.Relay.Guards");
            // Throws (and so stops start-up) when a service account has the device login's username.
            RelayGuards.Attach(server, app.Services.GetRequiredService<PublishRateLimiter>(), relayAuth,
                app.Services.GetRequiredService<RelayClock>(), devicePort, guardsLogger,
                asksForApproval ? app.Services.GetRequiredService<IBroadcastApproval>() : null);
        });

        app.MapGet("/", () => Results.Text("RelayMessenger.Relay"));

        app.Run();
        return 0;
    }
}
