using Microsoft.AspNetCore.Server.Kestrel.Core;
using MQTTnet.AspNetCore;
using MQTTnet.Server;
using RelayMessenger.Server.Access;
using RelayMessenger.Server.Broker;
using RelayMessenger.Server.History;
using RelayMessenger.Server.Hosting;
using RelayMessenger.Server.Settings;

var builder = WebApplication.CreateBuilder(args);
// Secrets stay out of git: the radio login (RelayAuth:Device) goes in a git-ignored appsettings.Local.json next to the
// relay (dotnet publish copies it from the project folder), or in RelayAuth__Device__Username / __Password variables.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);
// Environment variables and the command line still win over that file, as they do over appsettings*.json (a deploy, or
// the regression stack's RelayAdmin__AdminKeys__0, must not be overridden by a developer's local file).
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
            e.ListenOptions.UseMqtt();
        }));
// Connections on the radio port must log in as a radio; with no radio endpoint, only a username marks one (see ClientKinds).
var devicePort = HostingEndpoints.RadioPort(endpoints);

builder.Services.AddConnections(); // the /msh MQTT-over-WebSocket endpoint is a connection handler

// Hosted MQTT broker
builder.Services.AddHostedMqttServer(optionsBuilder =>
{
    optionsBuilder
        .WithoutDefaultEndpoint() // Kestrel manages the radio port via UseMqtt()
        .WithTcpKeepAliveInterval(30)
        .WithTcpKeepAliveRetryCount(5)
        .WithTcpKeepAliveTime(60)
        .WithMaxPendingMessagesPerClient(2_000); // room for a replay burst; the dispatcher also paces itself
});

// Opt-in history: encrypted packets of kept channels, handed to a web client only when it asks (history.fetch).
builder.Services.AddOptions<HistoryOptions>().Bind(builder.Configuration.GetSection(HistoryOptions.SectionName));
builder.Services.AddSingleton(sp =>
{
    var file = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<HistoryOptions>>().Value.StateFile;
    var path = Path.IsPathRooted(file) ? file : Path.Combine(sp.GetRequiredService<IHostEnvironment>().ContentRootPath, file);
    return new RelayStateStore(path, sp.GetRequiredService<ILogger<RelayStateStore>>());
});
builder.Services.AddSingleton<ConversationStore>();
builder.Services.AddSingleton<RelayRequestHandler>();

builder.Services.AddOptions<RateLimitOptions>().Bind(builder.Configuration.GetSection(RateLimitOptions.SectionName));
builder.Services.AddSingleton<PublishRateLimiter>();
builder.Services.Configure<RelayAuthOptions>(builder.Configuration.GetSection(RelayAuthOptions.SectionName));
builder.Services.Configure<RelayAdminOptions>(builder.Configuration.GetSection(RelayAdminOptions.SectionName));

// WebSocket & Kestrel connection handler for MQTTnet
builder.Services.AddMqttConnectionHandler();

var app = builder.Build();

// No HTTPS redirection: the operator decides per endpoint (plain HTTP behind a proxy/tunnel, or https with a certificate).
HostingEndpoints.Log(endpoints, app.Logger);

app.UseWebSockets();

// Optional Origin allow-list for browser WebSockets (must run before the endpoint).
var relayAuth = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<RelayAuthOptions>>().Value;
// Without a radio login no radio can connect (RelayGuards refuses every device connection), so a missing login cannot
// let anyone in as a device: warn instead of refusing to start.
if (!relayAuth.Device.IsConfigured)
    app.Logger.LogWarning("No radio login configured (RelayAuth:Device): radios cannot connect.");
app.UseWebOriginCheck("/msh", relayAuth.Web.AllowedOrigins);

// WebSocket endpoint for browser MQTT traffic
app.MapMqtt("/msh");

app.UseMqttServer(server =>
{
    var guardsLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("RelayMessenger.Server.Guards");
    // ORDER MATTERS: guards (ACL, rate limit, auth) first, so a rejected publish is never stored.
    RelayGuards.Attach(server, app.Services.GetRequiredService<PublishRateLimiter>(), relayAuth,
        app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<RelayAdminOptions>>().Value,
        app.Services.GetRequiredService<RelayStateStore>(), devicePort, guardsLogger);
    HistoryWiring.Attach(server, app.Services.GetRequiredService<ConversationStore>(), app.Services.GetRequiredService<RelayRequestHandler>(), guardsLogger);
});

app.MapGet("/", () => Results.Text("RelayMessenger"));

app.Run();

public partial class Program { }
