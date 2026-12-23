using RelayMessenger.Server.Services.Common.Relay;

namespace RelayMessenger.Server.Services.History.Options;

/// <summary>The <c>History</c> configuration section. How much is stored is the store's own setting.</summary>
public sealed class HistoryOptions
{
    public const int DefaultPingIntervalSeconds = 5;

    /// <summary>
    /// False: no relay connection is made, the module's routes are 404, nothing is stored and no history is approved. The same without a
    /// store (<c>Store:Url</c>), whatever this says.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often History pings the relay, seconds. A half-open connection goes unnoticed for some 40 s, so <c>asOfMs</c> advances only on a real answer.</summary>
    public int PingIntervalSeconds { get; set; } = DefaultPingIntervalSeconds;

    /// <summary>History's read-only service account on the relay (<c>History:Relay</c>; the relay lists it under <c>RelayAuth:Services</c>).</summary>
    public RelayAccountOptions Relay { get; set; } = new();
}
