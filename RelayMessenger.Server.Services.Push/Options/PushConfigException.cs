namespace RelayMessenger.Server.Services.Push.Options;

/// <summary>The configuration cannot be used (or a generated secret cannot be saved): the service must not start.</summary>
public sealed class PushConfigException(string message) : Exception(message);
