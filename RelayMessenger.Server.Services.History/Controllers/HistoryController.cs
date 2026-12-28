using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.History.Services;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Controllers;

/// <summary>Sync, status, links, paging and cursors (any proven identity). Binds, authorises, calls the service, maps the result.</summary>
internal sealed class HistoryController(IHistoryService history) : HistoryControllerBase
{
    [HttpPost(ServicesRoutes.HistorySync)]
    [Authorize(Policy = ServicesAuth.Proven)]
    public async Task<ActionResult<HistorySyncResponse>> Sync(HistorySyncRequest request, CancellationToken ct)
        => From(await history.SyncAsync(Caller, request, ct));

    [HttpPost(ServicesRoutes.HistoryStatus)]
    [Authorize(Policy = ServicesAuth.Proven)]
    public async Task<ActionResult<HistoryStatusResponse>> Status(HistoryStatusRequest request, CancellationToken ct)
        => From(await history.StatusAsync(Caller, request, ct));

    [HttpPost(ServicesRoutes.HistoryLinks)]
    [Authorize(Policy = ServicesAuth.Proven)]
    public async Task<ActionResult<HistoryLinkResponse>> Links(HistoryLinkRequest request, CancellationToken ct)
        => From(await history.LinkAsync(Caller, request, ct));

    [HttpPost(ServicesRoutes.HistoryPage)]
    [Authorize(Policy = ServicesAuth.Proven)]
    public async Task<ActionResult<HistoryPageResponse>> Page(HistoryPageRequest request, CancellationToken ct)
        => From(await history.PageAsync(Caller, request, ct));

    [HttpPost(ServicesRoutes.HistoryCursors)]
    [Authorize(Policy = ServicesAuth.Proven)]
    public async Task<ActionResult> Cursors(HistoryCursorsRequest request, CancellationToken ct)
        => NoContentFrom(await history.SetCursorsAsync(Caller, request, ct));
}
