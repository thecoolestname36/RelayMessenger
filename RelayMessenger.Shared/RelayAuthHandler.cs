using MQTTnet;

namespace RelayMessenger.Shared;

/// <summary>
/// The client side of the relay identity check (see <see cref="RelayIdentityProof"/>): sends the hello in CONNECT and
/// answers the relay's one AUTH challenge. Used by the web client, by Relay Services and by the relay's tests, so all run the same code.
/// </summary>
public sealed class RelayAuthHandler : IMqttEnhancedAuthenticationHandler
{
    private readonly byte[] _privateKey;
    private readonly string _clientId;
    private readonly bool _asServices;

    public RelayAuthHandler(byte[] privateKey, string clientId, bool asServices = false)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        ArgumentException.ThrowIfNullOrEmpty(clientId);
        _privateKey = privateKey;
        _clientId = clientId;
        _asServices = asServices;
    }

    private static string Method(bool asServices) => asServices ? RelayProtocol.ServiceAuthMethod : RelayProtocol.AuthMethod;

    /// <summary>
    /// Sets the client id, the auth method with the hello (the public key; the relay derives the node from it) and this
    /// handler on <paramref name="builder"/>.
    /// The client id must be fixed here: the answer is bound to it. <paramref name="asServices"/>: the login of Relay Services, not a web client's.
    /// </summary>
    public static MqttClientOptionsBuilder Apply(MqttClientOptionsBuilder builder, byte[] privateKey, byte[] publicKey, string clientId, bool asServices = false)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder
            .WithClientId(clientId)
            .WithEnhancedAuthentication(Method(asServices), RelayIdentityProof.CreateHello(publicKey))
            .WithEnhancedAuthenticationHandler(new RelayAuthHandler(privateKey, clientId, asServices));
    }

    public Task HandleEnhancedAuthenticationAsync(MqttEnhancedAuthenticationEventArgs eventArgs)
    {
        ArgumentNullException.ThrowIfNull(eventArgs);
        // Always answer (a malformed challenge gets zeros, which the relay treats as "anonymous"): never leave the connect hanging.
        var answer = eventArgs.AuthenticationMethod == Method(_asServices)
            ? RelayIdentityProof.Answer(_asServices ? RelayIdentityProof.LoginTo.RelayAsServices : RelayIdentityProof.LoginTo.Relay, _privateKey, eventArgs.AuthenticationData ?? [], _clientId)
            : null;
        return eventArgs.SendAsync(new SendMqttEnhancedAuthenticationDataOptions { Data = answer ?? new byte[RelayIdentityProof.AnswerLength] },
            eventArgs.CancellationToken);
    }
}
