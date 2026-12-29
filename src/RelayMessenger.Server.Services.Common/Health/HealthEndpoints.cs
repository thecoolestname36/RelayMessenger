using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RelayMessenger.Server.Services.Common.Relay;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Health;

/// <summary><c>/health/live</c> (the process answers) and <c>/health/ready</c> (every registered relay connection is up).</summary>
internal static class HealthEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet(ServicesRoutes.HealthLive, () => Results.Text("live"));
        app.MapGet(ServicesRoutes.HealthReady, (RelayConnectionRegistry registry) =>
        {
            var down = registry.Snapshot().Where(c => !c.Connected).Select(c => c.Module).ToArray();
            return down.Length == 0
                ? Results.Text("ready")
                : Results.Text("not ready: " + string.Join(", ", down), statusCode: StatusCodes.Status503ServiceUnavailable);
        });
    }
}
