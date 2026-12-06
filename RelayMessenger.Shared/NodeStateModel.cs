namespace RelayMessenger.Shared;

public record NodeStateModel
{
    public uint Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    public double AltitudeMeters { get; init; }
    /// <summary>Meshtastic <c>Position.precision_bits</c>: how many high bits of lat/lon the node shares (0 or 32 = full precision).</summary>
    public int PrecisionBits { get; init; }
    public int Snr { get; init; }
    public int Rssi { get; init; }
    public DateTime LastSeen { get; init; }
    public string Region { get; init; } = "US";
    public string GatewayId { get; init; } = "default-gw";
    public DateTime Timestamp { get; init; }
}
