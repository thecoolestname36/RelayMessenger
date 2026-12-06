using System.Globalization;
using System.Text;
using MQTTnet.Packets;

namespace RelayMessenger.Server.Broker;

/// <summary>Small helpers for the relay's own MQTT user properties and time stamps.</summary>
public static class RelayWire
{
    /// <summary>A user property whose value is a number in invariant text form.</summary>
    public static MqttUserProperty Property(string name, long value)
        => new(name, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(value.ToString(CultureInfo.InvariantCulture)));

    /// <summary>Unix milliseconds of a UTC time.</summary>
    public static long ToUnixMs(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    /// <summary>The time for Unix milliseconds, clamped to the range <see cref="DateTime"/> holds (a request may send anything).</summary>
    public static DateTime FromUnixMs(long ms)
        => DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(ms, 0, 253_402_300_799_999L)).UtcDateTime;
}
