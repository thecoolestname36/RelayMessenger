namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>A CONNACK: the relay's clock (<c>server-time-ms</c>) and the local time it arrived, so a module reports its times in relay time.</summary>
public sealed record RelayConnected(long ServerTimeMs, DateTimeOffset At);
