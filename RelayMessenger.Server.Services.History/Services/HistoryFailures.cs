using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>The failures History gives, with the status codes of docs/relay-services-plan.md (400, 403, 409, 429, 503).</summary>
public static class HistoryFailures
{
    public static readonly HistoryFailure NotReady = new(503, ServicesErrors.NotReady, "History is not ready; try again shortly.");
    public static readonly HistoryFailure Forbidden = new(403, ServicesErrors.Forbidden, "You are not a member of this conversation.");
    public static readonly HistoryFailure WrongKey = new(400, ServicesErrors.WrongKey, "The member certificate does not verify for this key and channel.");
    public static readonly HistoryFailure Keyless = new(409, ServicesErrors.Keyless, "A channel with no encryption has no history.");
    public static readonly HistoryFailure NameTaken = new(409, ServicesErrors.NameTaken, "Another key already keeps history on a channel with this name and hash; rename the channel to keep its history.");
    public static readonly HistoryFailure Busy = new(429, ServicesErrors.Busy, "Too many leases.");

    public static HistoryFailure BadRequest(string detail) => new(400, ServicesErrors.BadRequest, detail);
}
