using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>The failures History gives, with the status codes of docs/relay-services-plan.md (400, 403, 404, 409, 503).</summary>
public static class HistoryFailures
{
    public static readonly HistoryFailure NotReady = new(503, ServicesErrors.NotReady, "History is not ready; try again shortly.");
    public static readonly HistoryFailure Forbidden = new(403, ServicesErrors.Forbidden, "You are not a member of this conversation.");

    public static readonly HistoryFailure UnknownLink = new(404, ServicesErrors.UnknownLink, "You have not said in this channel that you made such a link.");
    public static readonly HistoryFailure StampNeeded = new(409, ServicesErrors.StampNeeded, "A channel is served from a stamp of yours on. Sync gives you one.");

    public static HistoryFailure BadRequest(string detail) => new(400, ServicesErrors.BadRequest, detail);
}
