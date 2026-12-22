using MQTTnet;

namespace RelayMessenger.Shared;

/// <summary>
/// The client side of the relay identity check (see <see cref="RelayIdentityProof"/>): sends the hello in CONNECT and
/// answers the relay's one AUTH challenge. Used by the web client and by the relay's tests, so both run the same code.
/// </summary>
public sealed class RelayAuthHandler : IMqttEnhancedAuthenticationHandler
{
    private readonly byte[] _privateKey;
    private readonly string _clientId;

    public RelayAuthHandler(byte[] privateKey, string clientId)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        _privateKey = privateKey;
        _clientId = clientId;
    }

    /// <summary>
    /// Sets the client id, the auth method with the hello (the public key; the relay derives the node from it) and this
    /// handler on <paramref name="builder"/>.
    /// The client id must be fixed here: the answer is bound to it.
    /// </summary>
    public static MqttClientOptionsBuilder Apply(MqttClientOptionsBuilder builder, byte[] privateKey, byte[] publicKey, string clientId)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder
            .WithClientId(clientId)
            .WithEnhancedAuthentication(RelayProtocol.AuthMethod, RelayIdentityProof.CreateHello(publicKey))
            .WithEnhancedAuthenticationHandler(new RelayAuthHandler(privateKey, clientId));
    }

    public Task HandleEnhancedAuthenticationAsync(MqttEnhancedAuthenticationEventArgs eventArgs)
    {
        ArgumentNullException.ThrowIfNull(eventArgs);
        // Always answer (a malformed challenge gets zeros, which the relay treats as "anonymous"): never leave the connect hanging.
        var answer = eventArgs.AuthenticationMethod == RelayProtocol.AuthMethod
            ? RelayIdentityProof.Answer(RelayIdentityProof.LoginTo.Relay, _privateKey, eventArgs.AuthenticationData ?? [], _clientId)
            : null;
        return eventArgs.SendAsync(new SendMqttEnhancedAuthenticationDataOptions { Data = answer ?? new byte[RelayIdentityProof.AnswerLength] },
            eventArgs.CancellationToken);
    }
}
