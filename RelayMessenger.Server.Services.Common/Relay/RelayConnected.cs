namespace RelayMessenger.Server.Services.Common.Relay;

/// <summary>A CONNACK: the relay's clock (<c>server-time-ms</c>) and when it arrived, so a module can tell the relay's time later.</summary>
public sealed record RelayConnected(long ServerTimeMs, Moment At);
