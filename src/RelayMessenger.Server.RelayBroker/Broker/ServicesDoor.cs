using MQTTnet.Server;

namespace RelayMessenger.Server.RelayBroker.Broker;

/// <summary>
/// The endpoint for Relay Services alone. <paramref name="Key"/> is the public key they must prove there; null refuses everybody.
/// <paramref name="IsAt"/> says whether a connection came in there.
/// </summary>
public sealed record ServicesDoor(byte[]? Key, Func<ValidatingConnectionEventArgs, bool> IsAt);
