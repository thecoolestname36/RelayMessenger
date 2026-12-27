using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>The failures History gives, with the status codes of docs/relay-services-plan.md (400, 403, 404, 503).</summary>
public static class HistoryFailures
{
    public static readonly HistoryFailure NotReady = new(503, ServicesErrors.NotReady, "History is not ready; try again shortly.");
    public static readonly HistoryFailure Forbidden = new(403, ServicesErrors.Forbidden, "You are not a member of this conversation.");

    public static readonly HistoryFailure UnknownLink = new(404, ServicesErrors.UnknownLink, "No such link was made in this channel.");

    public static HistoryFailure BadRequest(string detail) => new(400, ServicesErrors.BadRequest, detail);
}
