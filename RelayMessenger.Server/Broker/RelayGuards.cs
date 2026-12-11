using System.Security.Cryptography;
using System.Text;
using MQTTnet.Exceptions;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using MQTTnet.Server;
using MQTTnet.Server.EnhancedAuthentication;
using RelayMessenger.Shared;
using RelayMessenger.Server.Access;
using RelayMessenger.Server.Settings;

namespace RelayMessenger.Server.Broker;

/// <summary>
/// Connection and publish guards: who may connect (radio login or our identity check), the topic ACL (publish: <c>msh/</c>
/// and the relay request topic; subscribe: <c>msh/</c> only) and the web publish rate limit.
/// MUST be attached before <see cref="HistoryWiring.Attach"/>: handlers run in registration order, and the history store
/// keeps a publish only while <c>ProcessPublish</c> is still true, so a rejected packet is never stored.
/// </summary>
public static class RelayGuards
{
    /// <summary>How long the identity check waits for the client's AUTH answer before treating the session as anonymous.</summary>
    private static readonly TimeSpan IdentityAnswerTimeout = TimeSpan.FromSeconds(10);

    public static void Attach(MqttServer server, PublishRateLimiter limiter, RelayAuthOptions auth, RelayAdminOptions admin, RelayStateStore state, int devicePort, ILogger logger)
    {
        var adminKeys = admin.ParseKeys(logger);
        // Public keys are not secret; the count and node numbers let an operator see which config the running relay loaded.
        logger.LogInformation("Relay admin keys loaded: {Count} (nodes {Nodes}).", adminKeys.Count, string.Join(", ", adminKeys.Select(k => MeshNodeNumber.FromPublicKey(k).ToString("x8"))));

        server.ValidatingConnectionAsync += async e =>
        {
            // Connection rules (docs/history-plan.md section 7). A username means a radio, wherever it connected: our
            // web client never sends one, and a radio never sends our auth method. Any auth method on a CONNECT that
            // has a username is ignored, so a login can never turn into an admin or approved web session.
            var hasUser = !string.IsNullOrEmpty(e.UserName);
            if (hasUser || ClientKinds.IsDevicePort(e.ChannelAdapter, devicePort))
            {
                // Without a configured login no radio can connect at all (fail closed). Never log the password.
                if (!auth.Device.IsConfigured || !hasUser || !Matches(auth.Device, e.UserName, e.RawPassword))
                {
                    logger.LogInformation("Refused device connection {Client} from {Remote}: bad username or password (username '{User}').", e.ClientId, e.RemoteEndPoint, e.UserName);
                    e.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
                    return;
                }
                // Stored only for a logged-in device, so Device in the session also means "trusted radio".
                e.SessionItems[ClientKinds.SessionKey] = ClientKind.Device;
                return; // no publish limit, no rate properties: logged-in radios are relayed as they send
            }

            // The WebSocket endpoint: only our web client (auth method, no username) gets in. MQTT 3.1.1 has no auth
            // method, so a 3.1.1 connection without a username is refused too. Chosen reason: BadAuthenticationMethod
            // for both "no method" and "unknown method".
            if (e.AuthenticationMethod != RelayProtocol.AuthMethod)
            {
                logger.LogInformation("Refused connection {Client} from {Remote}: no login and no/unknown authentication method.", e.ClientId, e.RemoteEndPoint);
                e.ReasonCode = MqttConnectReasonCode.BadAuthenticationMethod;
                return;
            }

            var identity = await CheckIdentityAsync(e, adminKeys, state, logger);
            e.SessionItems[ClientKinds.SessionKey] = ClientKind.Web;
            e.SessionItems[RelayIdentities.SessionKey] = identity;
            e.ResponseUserProperties ??= new List<MqttUserProperty>();
            e.ResponseUserProperties.Add(new MqttUserProperty(RelayProtocol.AccessProperty, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(identity.Access)));

            // Tell the client the publish limit it is held to (web sessions only).
            if (limiter.Enabled)
            {
                var rule = limiter.WebRule;
                e.ResponseUserProperties.Add(RelayWire.Property(RelayProtocol.RateIntervalProperty, PublishRateLimiter.IntervalMs(rule)));
                e.ResponseUserProperties.Add(RelayWire.Property(RelayProtocol.RateBurstProperty, rule.Burst));
            }
        };

        var forwarded = new ForwardedWebPackets();
        server.InterceptingPublishAsync += args =>
        {
            var topic = args.ApplicationMessage.Topic;
            if (!TopicAcl.IsAllowedPublish(topic))
            {
                args.ProcessPublish = false;
                args.Response.ReasonCode = MqttPubAckReasonCode.NotAuthorized; // a refused publish is never acknowledged as accepted
                logger.LogWarning("Blocked unauthorized publish attempt on topic: {Topic}", topic);
                return Task.CompletedTask;
            }

            // RADIO SAFETY: never keep a retained message. The broker would hand it to every later subscriber, e.g. a
            // radio when it next connects, putting an old packet on the air. Live delivery is unchanged.
            args.ApplicationMessage.Retain = false;

            var kind = ClientKinds.Get(args.SessionItems);
            var decision = limiter.Check(args.ClientId, kind);
            if (decision == PublishRateLimiter.Decision.Allowed)
            {
                if (kind != ClientKind.Web || topic == RelayProtocol.RequestTopic) return Task.CompletedTask;
                // A web client sends mesh packets as QoS 1, to know that we have them. That is between it and us: radios
                // subscribe with QoS 1, and nothing may wait for (or be repeated to) a radio, so it goes on as QoS 0.
                args.ApplicationMessage.QualityOfServiceLevel = MqttQualityOfServiceLevel.AtMostOnce;
                // RADIO SAFETY: a packet sent again because our acknowledgment got lost is acknowledged, but not passed on again.
                if (!forwarded.TryAdd(topic, args.ApplicationMessage.Payload))
                {
                    args.ProcessPublish = false;
                    logger.LogDebug("Client {Client} sent a packet again that was already passed on.", args.ClientId);
                }
                return Task.CompletedTask;
            }

            args.ProcessPublish = false; // dropped: not delivered, not stored for replay
            args.Response.ReasonCode = MqttPubAckReasonCode.QuotaExceeded; // so the client knows this one did not get through
            if (decision == PublishRateLimiter.Decision.ExceededFirstTime)
            {
                logger.LogWarning("Client {Client} exceeded its publish rate limit; disconnecting it.", args.ClientId);
                // Not awaited: this runs inside the client's own packet loop. (MQTTnet's StopAsync sends the MQTT 5
                // DISCONNECT with the reason, then closes; for 3.1.1 clients it just closes.)
                var clientId = args.ClientId;
                _ = Task.Run(async () =>
                {
                    try { await server.DisconnectClientAsync(clientId, new MqttServerClientDisconnectOptions { ReasonCode = MqttDisconnectReasonCode.MessageRateTooHigh, ReasonString = "Message rate too high" }); }
                    catch (Exception ex) { logger.LogDebug(ex, "Disconnecting {Client} failed (already gone?).", clientId); }
                });
            }
            return Task.CompletedTask;
        };

        // Nobody may subscribe outside msh/: in particular not to relay/# (answers are put into the session directly).
        server.InterceptingSubscriptionAsync += args =>
        {
            var topic = args.TopicFilter?.Topic;
            if (!TopicAcl.IsAllowedTopic(topic))
            {
                logger.LogWarning("Blocked unauthorized subscription attempt on topic filter: {Topic}", topic);
                args.ProcessSubscription = false;
                args.CloseConnection = true;
            }
            return Task.CompletedTask;
        };

        server.ClientDisconnectedAsync += args =>
        {
            limiter.Remove(args.ClientId);
            return Task.CompletedTask;
        };
    }

    /// <summary>
    /// The identity check (MQTT 5 enhanced authentication, see <see cref="RelayIdentityProof"/>). A failed proof never
    /// refuses a connection: a malformed hello, a wrong or missing answer, or an exchange error gives an anonymous session.
    /// Only a client that has gone away stops the connect (the exception propagates; nobody is left to answer). The relay
    /// challenges every key, known or not, so the answer reveals nothing about who is an admin.
    /// <para>
    /// The session's node is never a claim: it is derived from the key (<see cref="MeshNodeNumber.FromPublicKey"/>, as
    /// Meshtastic firmware 2.8 numbers nodes), so a proven key always comes with its own node. A key whose number is
    /// reserved (no web client makes one) is anonymous.
    /// </para>
    /// </summary>
    private static async Task<RelayIdentity> CheckIdentityAsync(ValidatingConnectionEventArgs e, IReadOnlyList<byte[]> adminKeys, RelayStateStore state, ILogger logger)
    {
        if (!RelayIdentityProof.TryParseHello(e.AuthenticationData ?? [], out var publicKey))
            return new RelayIdentity([], 0, RelayAccess.Anonymous);
        var node = MeshNodeNumber.FromPublicKey(publicKey);
        if (!MeshNodeNumber.IsUsable(node)) return new RelayIdentity(publicKey, node, RelayAccess.Anonymous);

        var (oneTimePrivateKey, challenge) = RelayIdentityProof.CreateChallenge();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(e.CancellationToken);
        timeout.CancelAfter(IdentityAnswerTimeout);
        var proven = false;
        try
        {
            var result = await e.ExchangeEnhancedAuthenticationAsync(new ExchangeEnhancedAuthenticationOptions { AuthenticationData = challenge }, timeout.Token);
            proven = result.AuthenticationData is { } answer && RelayIdentityProof.Verify(oneTimePrivateKey, publicKey, challenge, e.ClientId, answer);
        }
        catch (MqttCommunicationException) { throw; } // the client closed the connection
        catch (OperationCanceledException) when (!e.CancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Identity check for {Client} timed out; treating it as anonymous.", e.ClientId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation(ex, "Identity check for {Client} failed; treating it as anonymous.", e.ClientId);
        }
        finally { Array.Clear(oneTimePrivateKey); }

        if (!proven) return new RelayIdentity(publicKey, node, RelayAccess.Anonymous);

        // Admin (config) wins over approved (state file); anything else is anonymous.
        var admin = false;
        foreach (var key in adminKeys) admin |= CryptographicOperations.FixedTimeEquals(key, publicKey); // no short-circuit
        if (admin) return new RelayIdentity(publicKey, node, RelayAccess.Admin, true);

        return new RelayIdentity(publicKey, node, state.IsApproved(KeyText.Of(publicKey)) ? RelayAccess.Approved : RelayAccess.Anonymous, true);
    }

    private static bool Matches(RelayDeviceAuthOptions expected, string? userName, byte[]? rawPassword)
    {
        var user = FixedTimeEquals(Encoding.UTF8.GetBytes(expected.Username!), Encoding.UTF8.GetBytes(userName ?? ""));
        var pass = FixedTimeEquals(Encoding.UTF8.GetBytes(expected.Password!), rawPassword ?? []);
        return user & pass; // no short-circuit
    }

    private static bool FixedTimeEquals(byte[] a, byte[] b) => CryptographicOperations.FixedTimeEquals(a, b);
}
