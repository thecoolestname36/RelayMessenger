using RelayMessenger.Server.Services.Common.Relay;

namespace RelayMessenger.Server.Services.History.Options;

/// <summary>The <c>History</c> configuration section.</summary>
public sealed class HistoryOptions
{
    public const int DefaultMaxPackets = 50_000;
    public const int DefaultPingIntervalSeconds = 5;

    /// <summary>
    /// False: no relay connection is made, <c>sync</c> and <c>page</c> and every write answer 503 <c>not-ready</c>, and
    /// <c>IKeptConversations.IsEnabled</c> is false (Push then offers and alerts nothing).
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Safety net on stored packets; when reached, untrusted packets go first. With a store (<c>Store:Url</c>), its own <c>History:MaxPackets</c> counts instead.</summary>
    public int MaxPackets { get; set; } = DefaultMaxPackets;

    /// <summary>How often History pings the relay, seconds. A half-open connection goes unnoticed for some 40 s, so <c>asOfMs</c> advances only on a real answer.</summary>
    public int PingIntervalSeconds { get; set; } = DefaultPingIntervalSeconds;

    /// <summary>History's read-only service account on the relay (<c>History:Relay</c>; the relay lists it under <c>RelayAuth:Services</c>).</summary>
    public RelayAccountOptions Relay { get; set; } = new();
}
