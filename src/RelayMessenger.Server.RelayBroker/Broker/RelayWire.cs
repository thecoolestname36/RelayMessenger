using System.Globalization;
using System.Text;
using MQTTnet.Packets;

namespace RelayMessenger.Server.RelayBroker.Broker;

/// <summary>Small helpers for the relay's own MQTT user properties.</summary>
public static class RelayWire
{
    /// <summary>A user property whose value is a number in invariant text form.</summary>
    public static MqttUserProperty Property(string name, long value)
        => new(name, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(value.ToString(CultureInfo.InvariantCulture)));

    /// <summary>A user property with a text value.</summary>
    public static MqttUserProperty Property(string name, string value)
        => new(name, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(value));
}
