using System.Globalization;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>
/// One message a module's relay connection received: topic, payload, the MQTT 5 user properties the relay set
/// (<see cref="RelayProperties"/>; a client cannot forge them, the relay strips its own names first) and the app headers a web
/// app sent (<see cref="AppHeaders"/>, names starting <see cref="AppHeaders.Prefix"/>; the relay passes only those to service
/// accounts) and when it arrived here.
/// </summary>
public sealed record RelayPacket(string Topic, ReadOnlyMemory<byte> Payload, IReadOnlyDictionary<string, string> Properties, DateTimeOffset ReceivedAt)
{
    /// <summary><see cref="RelayProperties.Source"/>, or null.</summary>
    public string? Source => Properties.GetValueOrDefault(RelayProperties.Source);

    /// <summary><see cref="RelayProperties.Key"/> (with <see cref="RelayProperties.SourceWebProven"/>), or null.</summary>
    public string? Key => Properties.GetValueOrDefault(RelayProperties.Key);

    /// <summary><see cref="RelayProperties.Time"/>, or null when missing or unreadable (History then does not store the packet).</summary>
    public long? RelayTimeMs
        => long.TryParse(Properties.GetValueOrDefault(RelayProperties.Time), NumberStyles.None, CultureInfo.InvariantCulture, out var ms) ? ms : null;
}
