using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RelayMessenger.Server.RelayBroker.Approval;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.RelayBroker.UnitTests;

/// <summary>
/// The relay's endpoint for Relay Services on a free loopback port, beside a <see cref="TestRelay"/>, whose broker has a TCP listener only: the real
/// <c>/approval</c> (<see cref="SocketBroadcastApproval"/>) and a <c>/msh</c> that hands the bytes on to that broker.
/// </summary>
internal sealed class TestApprovalEndpoint : IAsyncDisposable
{
    private readonly WebApplication _app;

    private TestApprovalEndpoint(WebApplication app, SocketBroadcastApproval approval) { _app = app; Approval = approval; }

    /// <summary>What a relay that has Relay Services registered asks.</summary>
    public SocketBroadcastApproval Approval { get; }

    /// <summary>The broker behind <c>/msh</c>.</summary>
    public int BrokerPort { get; set; }

    /// <summary><c>ws://127.0.0.1:port/msh</c>, as <c>Services:RelayUrl</c> has it.</summary>
    public string RelayUrl { get; private set; } = "";
    public Uri ApprovalUrl => new(new Uri(RelayUrl), BroadcastCheck.Route);

    /// <summary>It takes the key of <see cref="TestRelay.Services"/>, or nobody.</summary>
    public static async Task<TestApprovalEndpoint> StartAsync(ILogger? log = null, TimeSpan? timeout = null, TimeProvider? time = null, bool hasKey = true, bool asks = true)
    {
        // An empty builder reads no settings: the relay's own appsettings.json lies beside the tests, with its fixed ports.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddRoutingCore();
        var app = builder.Build();
        app.UseWebSockets();
        var approval = new SocketBroadcastApproval(hasKey ? TestRelay.Services.PublicKey : null, asks, time ?? TimeProvider.System, log ?? new CapturingLogger(),
            app.Lifetime.ApplicationStopping, timeout);
        var endpoint = new TestApprovalEndpoint(app, approval);
        app.Map(BroadcastCheck.Route, approval.HandleAsync);
        app.Map("/msh", endpoint.ForwardAsync);
        await app.StartAsync();
        endpoint.RelayUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single().Replace("http://", "ws://") + "/msh";
        return endpoint;
    }

    private async Task ForwardAsync(HttpContext context)
    {
        using var socket = await context.WebSockets.AcceptWebSocketAsync("mqtt");
        using var broker = new TcpClient();
        using var end = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _app.Lifetime.ApplicationStopping);
        await broker.ConnectAsync(IPAddress.Loopback, BrokerPort, end.Token);
        var stream = broker.GetStream();
        async Task In()
        {
            var buffer = new byte[16 * 1024];
            while (await socket.ReceiveAsync(buffer.AsMemory(), end.Token) is { MessageType: not WebSocketMessageType.Close } part) await stream.WriteAsync(buffer.AsMemory(0, part.Count), end.Token);
        }
        async Task Out()
        {
            var buffer = new byte[16 * 1024];
            while (await stream.ReadAsync(buffer, end.Token) is > 0 and var length) await socket.SendAsync(buffer.AsMemory(0, length), WebSocketMessageType.Binary, true, end.Token);
        }
        var both = new[] { In(), Out() };
        await Task.WhenAny(both);
        await end.CancelAsync();
        try { await Task.WhenAll(both); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or WebSocketException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
