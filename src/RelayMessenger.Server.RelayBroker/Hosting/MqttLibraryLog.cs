using MQTTnet.Diagnostics.Logger;

namespace RelayMessenger.Server.RelayBroker.Hosting;

/// <summary>
/// MQTTnet's own log in ours: it throws away what it catches (an exception in one of our handlers too) unless it has a
/// logger. Its warnings are clients that went away, so they are for debugging only.
/// </summary>
internal sealed class MqttLibraryLog(ILoggerFactory loggers) : IMqttNetLogger
{
    private readonly ILogger _log = loggers.CreateLogger("MQTTnet");

    public bool IsEnabled => true;

    public void Publish(MqttNetLogLevel level, string source, string message, object[]? parameters, Exception? exception)
    {
        var to = level switch { MqttNetLogLevel.Error => LogLevel.Error, MqttNetLogLevel.Warning => LogLevel.Debug, _ => LogLevel.Trace };
        if (!_log.IsEnabled(to)) return;
        var text = parameters is { Length: > 0 } ? string.Format(System.Globalization.CultureInfo.InvariantCulture, message, parameters) : message;
        _log.Log(to, exception, "{Source}: {Message}", source, text);
    }
}
